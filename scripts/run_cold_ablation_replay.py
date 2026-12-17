#!/usr/bin/env python3
"""
Controlled Cold-Cache & Single-Factor LLM Ablation Replay (Reviewer B)
=====================================================================
Uses the exact 1,200 telemetry snapshots from llm_replay_records.csv with
identical reference labels, starting from a completely EMPTY cache (0 entries).

Modes (vary one feature at a time):
  1. v2_raw_nocache       : Latest telemetry only, no threshold policy, no cache
  2. v2_threshold_nocache : Latest telemetry + threshold policy, no cache
  3. v2_window10s_nocache : Latest + 10s worst-case window, no threshold policy, no cache
  4. v3_full_cold_cache   : Latest + 10s window + threshold policy + fresh empty SHA-256 cache

Real-time monitoring:
  - Live progress bar & metrics in terminal (stdout, flushed every request)
  - Live log file (<out-dir>/replay_monitor.log) for `tail -f`
  - Per-mode CSV, 3x3 confusion matrix, and ablation_summary.json
"""

from __future__ import annotations

import argparse
import collections
import csv
import hashlib
import json
import os
import sqlite3
import statistics
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
DEFAULT_INPUT = REPO_ROOT / "results" / "llm_replay" / "llm_replay_records.csv"
DEFAULT_OUTDIR = REPO_ROOT / "results" / "llm_cold_ablation_rerun"
ANOMALY_LABELS = [
    "battery_warning",
    "battery_critical",
    "gps_degraded",
    "gps_lost",
    "rapid_descent",
    "link_degraded",
]
STATUS_SYNONYMS = {
    "CRITICAL": "CRITICAL",
    "KRITIS": "CRITICAL",
    "EMERGENCY": "CRITICAL",
    "DANGER": "CRITICAL",
    "WARNING": "WARNING",
    "WARN": "WARNING",
    "PERINGATAN": "WARNING",
    "GOOD": "GOOD",
    "NORMAL": "GOOD",
    "SAFE": "GOOD",
}
ALL_MODES = [
    "v2_raw_nocache",
    "v2_threshold_nocache",
    "v2_window10s_nocache",
    "v3_full_cold_cache",
]


def extract_latest_only(summary: str) -> str:
    marker = "\nWORST VALID CONDITION IN LAST 10 SECONDS:"
    idx = summary.find(marker)
    return summary[:idx].strip() if idx != -1 else summary.strip()


def build_prompt(summary: str, use_thresholds: bool) -> str:
    labels = ", ".join(ANOMALY_LABELS)
    if not use_thresholds:
        return (
            "Anda adalah modul klasifikasi keselamatan telemetri UAV. Analisis snapshot "
            "berikut tanpa mengetahui skenario eksperimen atau ground truth.\n\n"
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


def call_openrouter(
    endpoint: str,
    api_key: str,
    model: str,
    prompt: str,
    temperature: float = 0.1,
    max_tokens: int = 400,
    retries: int = 3,
) -> tuple[str, float, int, int, int, str]:
    payload = {
        "model": model,
        "messages": [{"role": "user", "content": prompt}],
        "temperature": temperature,
        "max_tokens": max_tokens,
        "response_format": {"type": "json_object"},
    }
    data = json.dumps(payload).encode("utf-8")
    headers = {
        "Content-Type": "application/json",
        "Authorization": f"Bearer {api_key}",
    }
    last_err = ""
    for attempt in range(retries):
        t0 = time.perf_counter()
        req = urllib.request.Request(endpoint, data=data, headers=headers, method="POST")
        try:
            with urllib.request.urlopen(req, timeout=45) as resp:
                body = json.loads(resp.read().decode("utf-8"))
                lat_ms = (time.perf_counter() - t0) * 1000.0
                content = body["choices"][0]["message"]["content"]
                usage = body.get("usage", {})
                in_tok = int(usage.get("prompt_tokens", 0))
                out_tok = int(usage.get("completion_tokens", 0))
                return content, lat_ms, resp.status, in_tok, out_tok, ""
        except urllib.error.HTTPError as e:
            lat_ms = (time.perf_counter() - t0) * 1000.0
            last_err = f"HTTP {e.code}: {e.read().decode('utf-8', errors='ignore')[:180]}"
            if attempt < retries - 1:
                time.sleep(1.0 * (2**attempt))
        except Exception as e:
            last_err = str(e)[:180]
            if attempt < retries - 1:
                time.sleep(1.0 * (2**attempt))
    return "", 0.0, 0, 0, 0, last_err


def parse_llm_json(raw: str) -> tuple[bool, str, list[str]]:
    text = raw.strip()
    if text.startswith("```"):
        text = text.strip("`").lstrip("json").strip()
    try:
        obj = json.loads(text)
    except Exception:
        return False, "INVALID_JSON", []
    raw_st = str(obj.get("status", "")).strip().upper()
    st = STATUS_SYNONYMS.get(raw_st, "INVALID_STATUS")
    anoms = obj.get("detected_anomalies", [])
    if not isinstance(anoms, list):
        anoms = []
    return st in ("GOOD", "WARNING", "CRITICAL"), st, [str(a) for a in anoms]


def format_eta(seconds: float) -> str:
    if seconds <= 0 or seconds > 86400:
        return "--"
    m, s = divmod(int(seconds), 60)
    return f"{m}m{s:02d}s" if m else f"{s}s"


def run_mode(
    mode: str,
    rows: list[dict[str, str]],
    out_dir: Path,
    endpoint: str,
    api_key: str,
    model: str,
    in_cost_1m: float,
    out_cost_1m: float,
    dry_run: bool,
    log_file,
) -> dict:
    use_window = mode in ("v2_window10s_nocache", "v3_full_cold_cache")
    use_thresholds = mode in ("v2_threshold_nocache", "v3_full_cold_cache")
    use_cache = mode == "v3_full_cold_cache"

    cache_db = out_dir / f"{mode}_cold_cache.sqlite"
    if cache_db.exists():
        cache_db.unlink()
    conn = sqlite3.connect(cache_db) if use_cache else None
    if conn:
        conn.execute("CREATE TABLE cache (key TEXT PRIMARY KEY, payload TEXT NOT NULL)")
        conn.commit()

    out_csv = out_dir / f"{mode}_results.csv"
    total = len(rows)
    hits = 0
    misses = 0
    correct = 0
    valid_json = 0
    latencies = []
    miss_latencies = []
    total_cost = 0.0
    cm = collections.Counter()
    t_start = time.monotonic()

    print(f"\n=== MODE: {mode} (n={total}, cache={'EMPTY(0)' if use_cache else 'OFF'}) ===", flush=True)
    log_file.write(f"\n=== START {mode} (n={total}) ===\n")
    log_file.flush()

    with open(out_csv, "w", newline="", encoding="utf-8") as f:
        writer = csv.DictWriter(
            f,
            fieldnames=[
                "request_id",
                "session_id",
                "scenario_id",
                "ground_truth_status",
                "llm_status",
                "parse_success",
                "cache_hit",
                "latency_ms",
                "input_tokens",
                "output_tokens",
                "incremental_cost_usd",
                "error_message",
            ],
        )
        writer.writeheader()

        for i, r in enumerate(rows, 1):
            summary = r["telemetry_summary"] if use_window else extract_latest_only(r["telemetry_summary"])
            prompt = build_prompt(summary, use_thresholds=use_thresholds)
            cache_key = hashlib.sha256(f"telemetry|{model}|json|{prompt}".encode("utf-8")).hexdigest()

            is_hit = False
            raw_resp = ""
            lat_ms = 0.0
            in_tok = 0
            out_tok = 0
            err = ""

            if use_cache and conn is not None:
                row_c = conn.execute("SELECT payload FROM cache WHERE key = ?", (cache_key,)).fetchone()
                if row_c is not None:
                    is_hit = True
                    hits += 1
                    raw_resp = row_c[0]
                    lat_ms = 0.05

            if not is_hit:
                misses += 1
                if dry_run:
                    raw_resp = json.dumps({
                        "status": r["ground_truth_status"],
                        "detected_anomalies": [],
                        "summary": "dry-run",
                        "recommendation": "dry-run",
                        "confidence": 1.0,
                    })
                    lat_ms = 1.0
                else:
                    raw_resp, lat_ms, _, in_tok, out_tok, err = call_openrouter(
                        endpoint=endpoint,
                        api_key=api_key,
                        model=model,
                        prompt=prompt,
                    )
                    if use_cache and conn is not None and raw_resp and not err:
                        conn.execute(
                            "INSERT OR REPLACE INTO cache (key, payload) VALUES (?, ?)",
                            (cache_key, raw_resp),
                        )
                        conn.commit()
                miss_latencies.append(lat_ms)

            ok, pred_st, _ = parse_llm_json(raw_resp) if raw_resp else (False, "ERROR", [])
            if ok:
                valid_json += 1
            gt = r["ground_truth_status"]
            if pred_st == gt:
                correct += 1
            cm[(gt, pred_st)] += 1
            latencies.append(lat_ms)

            inc_cost = 0.0 if is_hit else (in_tok * in_cost_1m + out_tok * out_cost_1m) / 1_000_000.0
            total_cost += inc_cost

            writer.writerow(
                {
                    "request_id": r["request_id"],
                    "session_id": r["session_id"],
                    "scenario_id": r["scenario_id"],
                    "ground_truth_status": gt,
                    "llm_status": pred_st,
                    "parse_success": ok,
                    "cache_hit": is_hit,
                    "latency_ms": round(lat_ms, 3),
                    "input_tokens": in_tok,
                    "output_tokens": out_tok,
                    "incremental_cost_usd": f"{inc_cost:.8f}",
                    "error_message": err,
                }
            )

            elapsed = time.monotonic() - t_start
            eta = (elapsed / i) * (total - i)
            pct = (i / total) * 100.0
            acc_now = (correct / i) * 100.0
            mean_lat = statistics.mean(latencies)
            status_line = (
                f"[{i:4d}/{total} | {pct:5.1f}%] {mode} | "
                f"HIT={hits:4d} MISS={misses:4d} | acc={acc_now:5.2f}% | "
                f"mean_lat={mean_lat:6.2f}ms | cost=${total_cost:.4f} | ETA={format_eta(eta)}"
            )
            if sys.stdout.isatty():
                print(f"\r{status_line}", end="", flush=True)
            elif i % 20 == 0 or i == total:
                print(status_line, flush=True)

            if i % 20 == 0 or i == total or err:
                log_file.write(status_line + (f" | ERR={err}" if err else "") + "\n")
                log_file.flush()

    if sys.stdout.isatty():
        print()
    if conn:
        conn.close()

    summary_obj = {
        "mode": mode,
        "model": model,
        "requests": total,
        "valid_json": valid_json,
        "cache_hits": hits,
        "cache_misses": misses,
        "cache_hit_pct": round(hits / total * 100.0, 2),
        "accuracy_all_pct": round(correct / total * 100.0, 2),
        "accuracy_valid_pct": round(correct / valid_json * 100.0, 2) if valid_json else 0.0,
        "mean_latency_ms": round(statistics.mean(latencies), 2),
        "median_miss_latency_ms": round(statistics.median(miss_latencies), 2) if miss_latencies else 0.0,
        "incremental_cost_usd": round(total_cost, 6),
        "confusion_matrix_3x3": {f"{k[0]}->{k[1]}": v for k, v in sorted(cm.items())},
    }
    print(
        f"DONE {mode}: acc={summary_obj['accuracy_all_pct']}% | "
        f"hits={hits}/{total} ({summary_obj['cache_hit_pct']}%) | "
        f"mean_lat={summary_obj['mean_latency_ms']} ms | "
        f"miss_med={summary_obj['median_miss_latency_ms']} ms | cost=${summary_obj['incremental_cost_usd']:.4f}",
        flush=True,
    )
    return summary_obj


def main() -> int:
    parser = argparse.ArgumentParser(description="Cold-Cache & Single-Factor LLM Ablation Replay")
    parser.add_argument("--input", type=Path, default=DEFAULT_INPUT)
    parser.add_argument("--out-dir", type=Path, default=DEFAULT_OUTDIR)
    parser.add_argument("--endpoint", default=os.getenv("LLM_REPLAY_ENDPOINT", "https://openrouter.ai/api/v1/chat/completions"))
    parser.add_argument("--api-key", default=os.getenv("OPENROUTER_API_KEY") or os.getenv("OPENAI_API_KEY") or "")
    parser.add_argument("--model", default=os.getenv("LLM_REPLAY_MODEL", "google/gemini-2.5-flash-lite"))
    parser.add_argument("--modes", nargs="+", default=ALL_MODES, choices=ALL_MODES)
    parser.add_argument("--max-requests", type=int, default=0, help="0 = all 1,200 snapshots")
    parser.add_argument("--input-cost-per-1m", type=float, default=0.10)
    parser.add_argument("--output-cost-per-1m", type=float, default=0.40)
    parser.add_argument("--dry-run", action="store_true", help="Test pipeline locally without API calls")
    args = parser.parse_args()

    if not args.dry_run and not args.api_key:
        print("ERROR: Set OPENROUTER_API_KEY atau kirim --api-key (atau gunakan --dry-run).", file=sys.stderr)
        return 1

    args.out_dir.mkdir(parents=True, exist_ok=True)
    with open(args.input, encoding="utf-8") as f:
        rows = list(csv.DictReader(f))
    if args.max_requests > 0:
        rows = rows[: args.max_requests]

    log_path = args.out_dir / "replay_monitor.log"
    print(f"Input: {args.input} ({len(rows)} snapshots)")
    print(f"Output dir: {args.out_dir}")
    print(f"Monitor log: tail -f \"{log_path}\"")

    results = []
    with open(log_path, "w", encoding="utf-8") as log_file:
        for m in args.modes:
            res = run_mode(
                mode=m,
                rows=rows,
                out_dir=args.out_dir,
                endpoint=args.endpoint,
                api_key=args.api_key,
                model=args.model,
                in_cost_1m=args.input_cost_per_1m,
                out_cost_1m=args.output_cost_per_1m,
                dry_run=args.dry_run,
                log_file=log_file,
            )
            results.append(res)

    summary_path = args.out_dir / "ablation_summary.json"
    with open(summary_path, "w", encoding="utf-8") as f:
        json.dump(results, f, indent=2)
    print(f"\nRingkasan tersimpan di: {summary_path}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
