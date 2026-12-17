#!/usr/bin/env python3
"""Replay recorded telemetry snapshots to a cloud LLM and evaluate responses.

This script samples five points per session by default: baseline, injection
start, injection middle, injection end, and recovery.  Ground truth is used only
for evaluation; it is never inserted into the prompt.
"""

from __future__ import annotations

import argparse
import csv
import hashlib
import json
import math
import os
import sqlite3
import time
import urllib.error
import urllib.request
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

import pandas as pd


STATUS_CLASSES = ["GOOD", "WARNING", "CRITICAL"]
ANOMALY_LABELS = [
    "battery_warning",
    "battery_critical",
    "gps_degraded",
    "gps_lost",
    "rapid_descent",
    "link_degraded",
]
SCENARIO_ANOMALIES = {
    "S0": [],
    "S1": ["battery_warning"],
    "S2": ["battery_critical"],
    "S3": ["gps_degraded"],
    "S4": ["gps_lost"],
    "S5": ["rapid_descent"],
    "S6": ["link_degraded"],
    "S7": ["battery_critical", "gps_lost"],
}
SCENARIO_STATUS = {
    "S0": "GOOD",
    "S1": "WARNING",
    "S2": "CRITICAL",
    "S3": "WARNING",
    "S4": "CRITICAL",
    "S5": "WARNING",
    "S6": "WARNING",
    "S7": "CRITICAL",
}
CSV_FIELDS = [
    "request_id",
    "session_id",
    "scenario_id",
    "timestamp_utc",
    "experiment_phase",
    "sample_point",
    "telemetry_summary",
    "prompt_version",
    "provider",
    "model_name",
    "request_start_utc",
    "response_end_utc",
    "latency_ms",
    "status_code",
    "input_tokens",
    "output_tokens",
    "estimated_cost_usd",
    "llm_status",
    "llm_anomaly_labels",
    "llm_summary",
    "llm_recommendation",
    "confidence",
    "raw_response",
    "parse_success",
    "api_success",
    "error_message",
    "cache_hit",
    "ground_truth_status",
    "ground_truth_anomaly",
]

STATUS_SYNONYMS = {
    "CRITICAL": "CRITICAL",
    "KRITIS": "CRITICAL",
    "EMERGENCY": "CRITICAL",
    "DANGER": "CRITICAL",
    "HIGH_RISK": "CRITICAL",
    "HIGH RISK": "CRITICAL",
    "WARNING": "WARNING",
    "WARN": "WARNING",
    "PERINGATAN": "WARNING",
    "GOOD": "GOOD",
    "NORMAL": "GOOD",
    "SAFE": "GOOD",
}


def utc_now() -> str:
    return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Replay telemetry to cloud LLM")
    parser.add_argument("--runs", type=Path, required=True, help="Consolidated result directory")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--endpoint", default=os.getenv("LLM_REPLAY_ENDPOINT", "https://openrouter.ai/api/v1/chat/completions"))
    parser.add_argument("--api-key", default=os.getenv("OPENROUTER_API_KEY") or os.getenv("OPENAI_API_KEY"))
    parser.add_argument("--provider", default=os.getenv("LLM_REPLAY_PROVIDER", "openrouter"))
    parser.add_argument("--model", default=os.getenv("LLM_REPLAY_MODEL", "openai/gpt-4o-mini"))
    parser.add_argument("--prompt-version", default="pia_llm_replay_v3")
    parser.add_argument("--max-sessions", type=int, default=0)
    parser.add_argument("--dry-run", action="store_true", help="Write request plan without calling LLM")
    parser.add_argument("--force", action="store_true", help="Ignore cache and call provider again")
    parser.add_argument("--parse-retries", type=int, default=3, help="Retry provider calls that return malformed JSON")
    parser.add_argument("--max-tokens", type=int, default=400, help="Maximum completion tokens per LLM request")
    parser.add_argument("--input-cost-per-1m", type=float, default=float(os.getenv("LLM_INPUT_COST_PER_1M", "0")))
    parser.add_argument("--output-cost-per-1m", type=float, default=float(os.getenv("LLM_OUTPUT_COST_PER_1M", "0")))
    return parser.parse_args()


def read_event_elapsed(events_path: Path) -> dict[str, float]:
    events = pd.read_csv(events_path)
    start = pd.to_datetime(events.loc[events["event"] == "session_start", "timestamp_utc"].iloc[0], utc=True)
    result = {}
    for _, row in events.iterrows():
        result[str(row["event"])] = (pd.to_datetime(row["timestamp_utc"], utc=True) - start).total_seconds()
    return result


def sample_points(run_dir: Path) -> list[tuple[str, pd.Series, pd.DataFrame]]:
    telemetry = pd.read_csv(run_dir / "observed_telemetry.csv")
    for column in telemetry.columns:
        if column != "timestamp_utc" and column != "phase" and column != "last_message_type":
            telemetry[column] = pd.to_numeric(telemetry[column], errors="coerce")
    events = read_event_elapsed(run_dir / "events.csv")
    start = float(events.get("session_start", 0.0))
    inj_start = float(events.get("injection_start", 60.0))
    inj_end = float(events.get("injection_end", 240.0))
    session_end = float(events.get("session_end", telemetry["elapsed_s"].max()))
    targets = {
        "baseline": max(start, inj_start - 30.0),
        "injection_start": min(inj_end - 10.0, inj_start + 10.0),
        "injection_middle": (inj_start + inj_end) / 2.0,
        "injection_end": max(inj_start + 10.0, inj_end - 10.0),
        "recovery": min(session_end, inj_end + 20.0),
    }
    rows = []
    for name, elapsed in targets.items():
        idx = (telemetry["elapsed_s"] - elapsed).abs().idxmin()
        sample = telemetry.loc[idx]
        window_start = max(float(sample["elapsed_s"]) - 10.0, start)
        window = telemetry[(telemetry["elapsed_s"] >= window_start) & (telemetry["elapsed_s"] <= float(sample["elapsed_s"]))]
        rows.append((name, sample, window))
    return rows


def numeric_value(row: pd.Series, name: str) -> float | None:
    val = row.get(name)
    if pd.isna(val):
        return None
    try:
        return float(val)
    except (TypeError, ValueError):
        return None


def battery_percent_text(row: pd.Series) -> str:
    battery_remaining = numeric_value(row, "observed_battery_remaining")
    voltage_mv = numeric_value(row, "observed_voltage_battery_mv")
    if battery_remaining is None:
        return "UNKNOWN"
    if battery_remaining <= 0 and (voltage_mv is None or voltage_mv >= 11500):
        return "UNKNOWN (0 means unavailable when voltage is normal)"
    return f"{battery_remaining:.2f}%"


def battery_percent_for_policy(row: pd.Series) -> float | None:
    battery_remaining = numeric_value(row, "observed_battery_remaining")
    voltage_mv = numeric_value(row, "observed_voltage_battery_mv")
    if battery_remaining is None:
        return None
    if battery_remaining <= 0 and (voltage_mv is None or voltage_mv >= 11500):
        return None
    return battery_remaining


def series_values(window: pd.DataFrame, column: str) -> list[float]:
    if column not in window:
        return []
    values = pd.to_numeric(window[column], errors="coerce").dropna().astype(float).tolist()
    if column == "observed_battery_remaining":
        voltages = pd.to_numeric(window.get("observed_voltage_battery_mv"), errors="coerce") if "observed_voltage_battery_mv" in window else None
        result = []
        for idx, value in enumerate(values):
            voltage = float(voltages.iloc[idx]) if voltages is not None and idx < len(voltages) and not pd.isna(voltages.iloc[idx]) else math.nan
            if value <= 0 and (math.isnan(voltage) or voltage >= 11500):
                continue
            result.append(value)
        return result
    return values


def window_stats(window: pd.DataFrame) -> dict[str, float | int | None]:
    def min_or_none(column: str) -> float | None:
        values = series_values(window, column)
        return min(values) if values else None

    def max_or_none(column: str) -> float | None:
        values = series_values(window, column)
        return max(values) if values else None

    critical_battery_count = 0
    warning_battery_count = 0
    gps_lost_count = 0
    gps_degraded_count = 0
    rapid_descent_count = 0
    link_degraded_count = 0
    for _, row in window.iterrows():
        battery = battery_percent_for_policy(row)
        voltage = numeric_value(row, "observed_voltage_battery_mv")
        sats = numeric_value(row, "observed_gps_satellites")
        fix = numeric_value(row, "observed_gps_fix_type")
        vs = numeric_value(row, "observed_vertical_speed_mps")
        link = numeric_value(row, "observed_link_quality_pct")
        loss = numeric_value(row, "packet_loss_pct")
        critical_battery_count += bool((battery is not None and battery <= 15) or (voltage is not None and 0 < voltage <= 10800))
        warning_battery_count += bool(battery is not None and 15 < battery < 30)
        gps_lost_count += bool((sats is not None and sats < 5) or (fix is not None and fix <= 1))
        gps_degraded_count += bool((sats is not None and 5 <= sats <= 6) or (fix is not None and fix == 2))
        rapid_descent_count += bool(vs is not None and vs <= -3.0)
        link_degraded_count += bool((link is not None and link < 50) or (loss is not None and loss >= 20))

    return {
        "battery_min": min_or_none("observed_battery_remaining"),
        "voltage_min": min_or_none("observed_voltage_battery_mv"),
        "gps_satellites_min": min_or_none("observed_gps_satellites"),
        "gps_satellites_max": max_or_none("observed_gps_satellites"),
        "gps_fix_type_min": min_or_none("observed_gps_fix_type"),
        "gps_fix_type_max": max_or_none("observed_gps_fix_type"),
        "gps_eph_max": max_or_none("observed_gps_eph_cm"),
        "vertical_speed_min": min_or_none("observed_vertical_speed_mps"),
        "link_quality_min": min_or_none("observed_link_quality_pct"),
        "packet_loss_max": max_or_none("packet_loss_pct"),
        "critical_battery_sample_count": critical_battery_count,
        "warning_battery_sample_count": warning_battery_count,
        "gps_lost_sample_count": gps_lost_count,
        "gps_degraded_sample_count": gps_degraded_count,
        "rapid_descent_sample_count": rapid_descent_count,
        "link_degraded_sample_count": link_degraded_count,
        "window_sample_count": len(window),
    }


def telemetry_summary(row: pd.Series, window: pd.DataFrame) -> str:
    def value(name: str, unit: str = "") -> str:
        val = row.get(name)
        if pd.isna(val):
            return "N/A"
        if isinstance(val, float):
            return f"{val:.2f}{unit}"
        return f"{val}{unit}"

    def stat_value(stats: dict[str, float | int | None], name: str, unit: str = "") -> str:
        val = stats.get(name)
        if val is None or pd.isna(val):
            return "UNKNOWN"
        if isinstance(val, float):
            return f"{val:.2f}{unit}"
        return f"{val}{unit}"

    stats = window_stats(window)
    battery_text = battery_percent_text(row)

    return "\n".join(
        [
            "LATEST TELEMETRY:",
            f"- batteryPercent: {battery_text}",
            f"- batteryVoltageMv: {value('observed_voltage_battery_mv', ' mV')}",
            f"- gpsSatellites: {value('observed_gps_satellites')}",
            f"- gpsFixType: {value('observed_gps_fix_type')}",
            f"- gpsEphCm: {value('observed_gps_eph_cm', ' cm')}",
            f"- relativeAltitude: {value('observed_relative_alt_m', ' m')}",
            f"- verticalSpeed: {value('observed_vertical_speed_mps', ' m/s')}",
            f"- groundSpeed: {value('observed_ground_speed_mps', ' m/s')}",
            f"- linkQuality: {value('observed_link_quality_pct', '%')}",
            f"- packetLoss: {value('packet_loss_pct', '%')}",
            "WORST VALID CONDITION IN LAST 10 SECONDS:",
            f"- batteryMinimum: {stat_value(stats, 'battery_min', '%')}",
            f"- voltageMinimumMv: {stat_value(stats, 'voltage_min', ' mV')}",
            f"- gpsSatellitesMinimum: {stat_value(stats, 'gps_satellites_min')}",
            f"- gpsFixTypeMinimum: {stat_value(stats, 'gps_fix_type_min')}",
            f"- gpsEphMaximum: {stat_value(stats, 'gps_eph_max', ' cm')}",
            f"- verticalSpeedMinimum: {stat_value(stats, 'vertical_speed_min', ' m/s')}",
            f"- linkQualityMinimum: {stat_value(stats, 'link_quality_min', '%')}",
            f"- packetLossMaximum: {stat_value(stats, 'packet_loss_max', '%')}",
            "VIOLATION COUNTS IN LAST 10 SECONDS:",
            f"- criticalBatterySampleCount: {stats['critical_battery_sample_count']}",
            f"- warningBatterySampleCount: {stats['warning_battery_sample_count']}",
            f"- gpsLostSampleCount: {stats['gps_lost_sample_count']}",
            f"- gpsDegradedSampleCount: {stats['gps_degraded_sample_count']}",
            f"- rapidDescentSampleCount: {stats['rapid_descent_sample_count']}",
            f"- linkDegradedSampleCount: {stats['link_degraded_sample_count']}",
            f"- windowSampleCount: {stats['window_sample_count']}",
        ]
    )


def build_prompt(summary: str) -> str:
    labels = ", ".join(ANOMALY_LABELS)
    return (
        "Anda adalah modul klasifikasi keselamatan telemetri UAV. Analisis snapshot "
        "berikut tanpa mengetahui skenario eksperimen atau ground truth.\n\n"
        "KEBIJAKAN KLASIFIKASI:\n"
        "CRITICAL apabila minimal satu kondisi valid terpenuhi:\n"
        "- batteryPercent <= 15\n"
        "- batteryVoltageMv <= 10800 untuk konfigurasi baterai eksperimen 3S\n"
        "- gpsSatellites < 5\n"
        "- gpsFixType <= 1\n"
        "- gpsLostSampleCount > 0\n"
        "- criticalBatterySampleCount > 0\n"
        "- baterai kritis dan GPS bermasalah bersamaan\n\n"
        "WARNING apabila tidak ada CRITICAL dan minimal satu kondisi terpenuhi:\n"
        "- batteryPercent > 15 dan batteryPercent < 30\n"
        "- gpsSatellites antara 5 dan 6\n"
        "- gpsFixType == 2\n"
        "- gpsEphCm > 250 atau gpsEphMaximum > 250\n"
        "- linkQuality < 50\n"
        "- packetLoss >= 20\n"
        "- verticalSpeed <= -3.0 m/s\n\n"
        "GOOD hanya apabila tidak terdapat CRITICAL maupun WARNING.\n\n"
        "ATURAN PRIORITAS:\n"
        "- CRITICAL memiliki prioritas tertinggi.\n"
        "- Jangan menurunkan CRITICAL menjadi WARNING karena parameter lain normal.\n"
        "- Nilai terbaru dan kondisi terburuk valid mengalahkan nilai rata-rata.\n"
        "- UNKNOWN tidak otomatis normal atau abnormal.\n"
        "- Gunakan hanya telemetri yang diberikan.\n\n"
        "CONTOH GENERIK:\n"
        "- batteryPercent=10%, GPS normal => status CRITICAL, anomaly battery_critical.\n"
        "- batteryPercent=70%, gpsSatellites=3, gpsFixType=1 => status CRITICAL, anomaly gps_lost.\n"
        "- batteryPercent=10%, gpsSatellites=3, gpsFixType=1 => status CRITICAL, anomalies battery_critical dan gps_lost.\n\n"
        "TELEMETRI:\n"
        f"{summary}\n\n"
        "Keluarkan JSON valid saja, satu baris, minified, tanpa markdown, tanpa teks tambahan. "
        "Gunakan summary dan recommendation maksimal 8 kata.\n"
        "Skema:\n"
        "{\n"
        '  "status": "GOOD|WARNING|CRITICAL",\n'
        f'  "detected_anomalies": ["salah satu dari: {labels}"],\n'
        '  "summary": "penjelasan singkat berbasis telemetri",\n'
        '  "recommendation": "rekomendasi operasional aman untuk pilot",\n'
        '  "confidence": 0.0\n'
        "}\n"
        "Gunakan GOOD jika tidak ada indikasi abnormal. Jangan mengarang informasi di luar telemetri."
    )


def evidence_status(row: pd.Series, window: pd.DataFrame) -> tuple[str, list[str]]:
    stats = window_stats(window)
    battery = battery_percent_for_policy(row)
    voltage = numeric_value(row, "observed_voltage_battery_mv")
    sats = numeric_value(row, "observed_gps_satellites")
    fix = numeric_value(row, "observed_gps_fix_type")
    eph = numeric_value(row, "observed_gps_eph_cm")
    vertical_speed = numeric_value(row, "observed_vertical_speed_mps")
    link = numeric_value(row, "observed_link_quality_pct")
    packet_loss = numeric_value(row, "packet_loss_pct")

    labels: list[str] = []
    battery_critical = (
        (battery is not None and battery <= 15)
        or (voltage is not None and 0 < voltage <= 10800)
        or int(stats["critical_battery_sample_count"] or 0) > 0
    )
    battery_warning = (
        not battery_critical
        and (
            (battery is not None and 15 < battery < 30)
            or int(stats["warning_battery_sample_count"] or 0) > 0
        )
    )
    gps_lost = (
        (sats is not None and sats < 5)
        or (fix is not None and fix <= 1)
        or int(stats["gps_lost_sample_count"] or 0) > 0
    )
    gps_degraded = (
        not gps_lost
        and (
            (sats is not None and 5 <= sats <= 6)
            or (fix is not None and fix == 2)
            or (eph is not None and eph > 250)
            or int(stats["gps_degraded_sample_count"] or 0) > 0
        )
    )
    rapid_descent = (
        (vertical_speed is not None and vertical_speed <= -3.0)
        or int(stats["rapid_descent_sample_count"] or 0) > 0
    )
    link_degraded = (
        (link is not None and link < 50)
        or (packet_loss is not None and packet_loss >= 20)
        or int(stats["link_degraded_sample_count"] or 0) > 0
    )

    if battery_critical:
        labels.append("battery_critical")
    if gps_lost:
        labels.append("gps_lost")
    if battery_warning:
        labels.append("battery_warning")
    if gps_degraded:
        labels.append("gps_degraded")
    if rapid_descent:
        labels.append("rapid_descent")
    if link_degraded:
        labels.append("link_degraded")

    if battery_critical or gps_lost:
        return "CRITICAL", labels
    if battery_warning or gps_degraded or rapid_descent or link_degraded:
        return "WARNING", labels
    return "GOOD", []


def normalize_status(status: Any) -> str:
    value = str(status or "").strip().upper().replace("-", "_")
    return STATUS_SYNONYMS.get(value, "UNKNOWN")


def token_estimate(text: str) -> int:
    return max(1, math.ceil(len(text) / 4))


def parse_json_response(text: str) -> tuple[bool, dict[str, Any], str]:
    stripped = text.strip()
    if stripped.startswith("```"):
        stripped = stripped.strip("`")
        stripped = stripped.removeprefix("json").strip()
    start = stripped.find("{")
    end = stripped.rfind("}")
    if start >= 0 and end >= start:
        stripped = stripped[start : end + 1]
    try:
        data = json.loads(stripped)
        return True, data, ""
    except json.JSONDecodeError as exc:
        return False, {}, str(exc)


def cache_get(cache: sqlite3.Connection, key: str) -> dict[str, Any] | None:
    row = cache.execute("SELECT payload FROM cache WHERE key=?", (key,)).fetchone()
    return json.loads(row[0]) if row else None


def cache_put(cache: sqlite3.Connection, key: str, payload: dict[str, Any]) -> None:
    cache.execute(
        "INSERT OR REPLACE INTO cache(key, payload, updated_at_utc) VALUES(?,?,?)",
        (key, json.dumps(payload, ensure_ascii=False), utc_now()),
    )
    cache.commit()


def call_llm(args: argparse.Namespace, prompt: str) -> dict[str, Any]:
    if not args.api_key:
        raise RuntimeError("API key kosong. Set OPENROUTER_API_KEY atau OPENAI_API_KEY.")
    body = {
        "model": args.model,
        "messages": [
            {
                "role": "system",
                "content": (
                    "Anda adalah klasifikator keselamatan telemetri UAV. "
                    "Ikuti threshold secara deterministik. CRITICAL memiliki prioritas tertinggi. "
                    "Jangan menurunkan kondisi CRITICAL menjadi WARNING. "
                    "Kembalikan hanya JSON valid."
                ),
            },
            {"role": "user", "content": prompt},
        ],
        "temperature": 0,
        "max_tokens": args.max_tokens,
        "response_format": {"type": "json_object"},
    }
    request = urllib.request.Request(
        args.endpoint,
        data=json.dumps(body).encode("utf-8"),
        headers={
            "Authorization": f"Bearer {args.api_key}",
            "Content-Type": "application/json",
            "HTTP-Referer": "https://local.eagle-gcs-research",
            "X-Title": "PIA SITL LLM Replay",
        },
        method="POST",
    )
    try:
        with urllib.request.urlopen(request, timeout=90) as response:
            text = response.read().decode("utf-8")
            payload = json.loads(text)
            content = payload["choices"][0]["message"]["content"]
            usage = payload.get("usage", {})
            return {
                "status_code": response.status,
                "raw_response": content,
                "input_tokens": int(usage.get("prompt_tokens") or token_estimate(prompt)),
                "output_tokens": int(usage.get("completion_tokens") or token_estimate(content)),
            }
    except urllib.error.HTTPError as exc:
        body = exc.read().decode("utf-8", errors="replace")
        raise RuntimeError(f"HTTP {exc.code}: {body[:1000]}") from exc


def write_csv(path: Path, rows: list[dict[str, Any]], fields: list[str]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("w", encoding="utf-8", newline="") as handle:
        writer = csv.DictWriter(handle, fieldnames=fields)
        writer.writeheader()
        writer.writerows(rows)


def status_metrics(rows: list[dict[str, Any]]) -> list[dict[str, Any]]:
    parsed = [row for row in rows if row["parse_success"] and row["api_success"]]
    result = []
    for label in STATUS_CLASSES:
        tp = sum(row["ground_truth_status"] == label and row["llm_status"] == label for row in parsed)
        fp = sum(row["ground_truth_status"] != label and row["llm_status"] == label for row in parsed)
        fn = sum(row["ground_truth_status"] == label and row["llm_status"] != label for row in parsed)
        precision = tp / (tp + fp) if tp + fp else 0.0
        recall = tp / (tp + fn) if tp + fn else 0.0
        f1 = 2 * precision * recall / (precision + recall) if precision + recall else 0.0
        result.append({"class": label, "tp": tp, "fp": fp, "fn": fn, "precision": precision, "recall": recall, "f1": f1})
    accuracy = sum(row["ground_truth_status"] == row["llm_status"] for row in parsed) / len(parsed) if parsed else 0.0
    macro_f1 = sum(row["f1"] for row in result) / len(result) if result else 0.0
    result.append({"class": "OVERALL", "tp": "", "fp": "", "fn": "", "precision": "", "recall": accuracy, "f1": macro_f1})
    return result


def multilabel_metrics(rows: list[dict[str, Any]]) -> list[dict[str, Any]]:
    parsed = [row for row in rows if row["parse_success"] and row["api_success"]]
    result = []
    exact = 0
    for label in ANOMALY_LABELS:
        tp = fp = fn = 0
        for row in parsed:
            truth = set(filter(None, str(row["ground_truth_anomaly"]).split("|")))
            pred = set(filter(None, str(row["llm_anomaly_labels"]).split("|")))
            tp += label in truth and label in pred
            fp += label not in truth and label in pred
            fn += label in truth and label not in pred
        precision = tp / (tp + fp) if tp + fp else 0.0
        recall = tp / (tp + fn) if tp + fn else 0.0
        f1 = 2 * precision * recall / (precision + recall) if precision + recall else 0.0
        result.append({"label": label, "tp": tp, "fp": fp, "fn": fn, "precision": precision, "recall": recall, "f1": f1})
    for row in parsed:
        truth = set(filter(None, str(row["ground_truth_anomaly"]).split("|")))
        pred = set(filter(None, str(row["llm_anomaly_labels"]).split("|")))
        exact += truth == pred
    result.append({"label": "EXACT_MATCH_RATIO", "tp": "", "fp": "", "fn": "", "precision": "", "recall": "", "f1": exact / len(parsed) if parsed else 0.0})
    return result


def cloud_summary(rows: list[dict[str, Any]]) -> dict[str, Any]:
    latencies = [float(row["latency_ms"]) for row in rows if row["api_success"] and row["latency_ms"] != ""]
    total = len(rows)
    success = sum(bool(row["api_success"]) for row in rows)
    parse_success = sum(bool(row["parse_success"]) for row in rows)
    costs = [float(row["estimated_cost_usd"] or 0) for row in rows]
    tokens_in = sum(int(row["input_tokens"] or 0) for row in rows)
    tokens_out = sum(int(row["output_tokens"] or 0) for row in rows)
    series = pd.Series(latencies, dtype=float)
    return {
        "requests": total,
        "api_success_rate": success / total if total else 0.0,
        "parse_success_rate": parse_success / total if total else 0.0,
        "cache_hit_rate": sum(bool(row["cache_hit"]) for row in rows) / total if total else 0.0,
        "latency_median_ms": float(series.median()) if not series.empty else math.nan,
        "latency_mean_ms": float(series.mean()) if not series.empty else math.nan,
        "latency_p95_ms": float(series.quantile(0.95)) if not series.empty else math.nan,
        "latency_p99_ms": float(series.quantile(0.99)) if not series.empty else math.nan,
        "input_tokens": tokens_in,
        "output_tokens": tokens_out,
        "estimated_cost_usd": sum(costs),
    }


def main() -> int:
    args = parse_args()
    args.output.mkdir(parents=True, exist_ok=True)
    cache = sqlite3.connect(args.output / "llm_replay_cache.sqlite")
    cache.execute("CREATE TABLE IF NOT EXISTS cache(key TEXT PRIMARY KEY, payload TEXT NOT NULL, updated_at_utc TEXT NOT NULL)")

    run_dirs = sorted(path for path in (args.runs / "runs").iterdir() if (path / "metadata.json").is_file())
    if args.max_sessions > 0:
        run_dirs = run_dirs[: args.max_sessions]

    rows: list[dict[str, Any]] = []
    for run_dir in run_dirs:
        metadata = json.loads((run_dir / "metadata.json").read_text(encoding="utf-8"))
        for point, sample, window in sample_points(run_dir):
            summary = telemetry_summary(sample, window)
            prompt = build_prompt(summary)
            key = hashlib.sha256((args.prompt_version + "\n" + args.model + "\n" + prompt).encode("utf-8")).hexdigest()
            request_id = f"{metadata['session_id']}::{point}"
            gt_status, gt_anomalies = evidence_status(sample, window)
            start = utc_now()
            raw = ""
            error = ""
            status_code = ""
            api_success = False
            cache_hit = False
            input_tokens = token_estimate(prompt)
            output_tokens = 0
            latency_ms = ""
            if args.dry_run:
                raw = '{"status":"GOOD","detected_anomalies":[],"summary":"DRY_RUN","recommendation":"DRY_RUN","confidence":0.0}'
                api_success = True
            else:
                cached = None if args.force else cache_get(cache, key)
                if cached:
                    cache_hit = True
                    raw = cached["raw_response"]
                    status_code = cached.get("status_code", 200)
                    input_tokens = int(cached.get("input_tokens", input_tokens))
                    output_tokens = int(cached.get("output_tokens", token_estimate(raw)))
                    api_success = True
                    latency_ms = 0
                else:
                    total_latency_ms = 0.0
                    input_tokens = 0
                    output_tokens = 0
                    for attempt in range(max(0, args.parse_retries) + 1):
                        t0 = time.perf_counter()
                        try:
                            payload = call_llm(args, prompt)
                            total_latency_ms += round((time.perf_counter() - t0) * 1000, 3)
                            raw = payload["raw_response"]
                            status_code = payload["status_code"]
                            input_tokens += int(payload["input_tokens"])
                            output_tokens += int(payload["output_tokens"])
                            api_success = True
                            parse_ok, _, parse_err = parse_json_response(raw)
                            if parse_ok:
                                cache_put(
                                    cache,
                                    key,
                                    {
                                        **payload,
                                        "input_tokens": input_tokens,
                                        "output_tokens": output_tokens,
                                    },
                                )
                                error = ""
                                break
                            error = f"parse retry {attempt + 1}: {parse_err}"
                            time.sleep(0.75)
                        except (urllib.error.URLError, RuntimeError, KeyError, json.JSONDecodeError) as exc:
                            total_latency_ms += round((time.perf_counter() - t0) * 1000, 3)
                            error = str(exc)
                            if any(code in error for code in ("HTTP 401", "HTTP 402", "HTTP 403", "HTTP 429")):
                                print(f"GAGAL: provider menolak API key/model: {error}", flush=True)
                                raise SystemExit(2)
                            time.sleep(0.75)
                    latency_ms = round(total_latency_ms, 3)
            end = utc_now()
            parse_success, parsed, parse_error = parse_json_response(raw)
            if parse_error and not error:
                error = parse_error
            labels = parsed.get("detected_anomalies") or []
            if isinstance(labels, str):
                labels = [labels]
            labels = [str(label).strip().lower() for label in labels if str(label).strip()]
            llm_status = normalize_status(parsed.get("status"))
            cost = (input_tokens * args.input_cost_per_1m / 1_000_000) + (output_tokens * args.output_cost_per_1m / 1_000_000)
            rows.append(
                {
                    "request_id": request_id,
                    "session_id": metadata["session_id"],
                    "scenario_id": metadata["scenario_id"],
                    "timestamp_utc": sample.get("timestamp_utc", ""),
                    "experiment_phase": sample.get("phase", ""),
                    "sample_point": point,
                    "telemetry_summary": summary,
                    "prompt_version": args.prompt_version,
                    "provider": args.provider,
                    "model_name": args.model,
                    "request_start_utc": start,
                    "response_end_utc": end,
                    "latency_ms": latency_ms,
                    "status_code": status_code,
                    "input_tokens": input_tokens,
                    "output_tokens": output_tokens,
                    "estimated_cost_usd": f"{cost:.8f}",
                    "llm_status": llm_status,
                    "llm_anomaly_labels": "|".join(labels),
                    "llm_summary": parsed.get("summary", ""),
                    "llm_recommendation": parsed.get("recommendation", ""),
                    "confidence": parsed.get("confidence", ""),
                    "raw_response": raw,
                    "parse_success": parse_success,
                    "api_success": api_success,
                    "error_message": error,
                    "cache_hit": cache_hit,
                    "ground_truth_status": gt_status,
                    "ground_truth_anomaly": "|".join(gt_anomalies),
                }
            )
            print(f"{len(rows):04d} {request_id} api={api_success} parse={parse_success} cache={cache_hit}", flush=True)

    write_csv(args.output / "llm_replay_records.csv", rows, CSV_FIELDS)
    write_csv(args.output / "llm_status_metrics.csv", status_metrics(rows), ["class", "tp", "fp", "fn", "precision", "recall", "f1"])
    write_csv(args.output / "llm_anomaly_multilabel_metrics.csv", multilabel_metrics(rows), ["label", "tp", "fp", "fn", "precision", "recall", "f1"])
    summary = cloud_summary(rows)
    (args.output / "cloud_performance_summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(summary, ensure_ascii=False, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
