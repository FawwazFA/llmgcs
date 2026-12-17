using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Pigeon_Uno.Core.Models;
using Pigeon_Uno.Core.Models.AI;
using Pigeon_Uno.Core.Services;
using Pigeon_Uno.Models;
using Pigeon_Uno.Services;
using Pigeon_Uno.Core.Services.Sar;
using Pigeon_Uno.Core.Models.Sar;
using Pigeon_Uno.ViewModels;

namespace Pigeon_Uno.Core.Services.AI;

public class VoiceCommandService : IVoiceCommandService
{
    /// <summary>
    /// Waktu tunggu konfirmasi perintah kritis.
    /// Dikurangi dari 15s ke 8s agar operator tidak perlu menunggu terlalu lama
    /// saat demo atau operasi nyata.
    /// </summary>
    private static readonly TimeSpan CriticalCommandConfirmationWindow = TimeSpan.FromSeconds(8);
    private readonly IMavLinkService? _mavLinkService;
    private readonly IVoiceRecognitionService? _voiceRecognitionService;
    private readonly ICameraService? _cameraService;
    private readonly IPIAHistoryStore? _historyStore;
    private readonly ISpeechService? _speechService;
    private readonly ISarReasoningService? _sarReasoning;
    private readonly ISarOperationsService? _sarOperations;
    private readonly LoRaViewModel? _loRaViewModel;
    private readonly AISettings _settings;
    private readonly Dictionary<VoiceCommand, string[]> _commandAliases;
    private TelemetrySnapshot? _latestSnapshot;
    private PendingCriticalCommand? _pendingCriticalCommand;
    private string? _lastError;

    public bool IsAvailable => IsVoiceCommandEnabled && (_voiceRecognitionService?.IsAvailable ?? false);
    public bool IsTextCommandAvailable => true;
    public bool IsListening { get; private set; }
    public float ConfidenceThreshold { get; set; }
    public string AvailabilityReason =>
        !IsVoiceCommandEnabled
            ? "Voice command dinonaktifkan di settings."
            : _voiceRecognitionService?.AvailabilityReason ?? "Voice recognition engine belum terdaftar.";
    public string? LastError => _lastError ?? _voiceRecognitionService?.LastError;

    /// <summary>
    /// Sisa waktu konfirmasi perintah kritis yang sedang pending.
    /// Null jika tidak ada perintah pending. Digunakan UI untuk countdown timer.
    /// </summary>
    public TimeSpan? PendingConfirmationTimeRemaining
    {
        get
        {
            if (_pendingCriticalCommand == null) return null;
            var remaining = _pendingCriticalCommand.ExpiresAtUtc - DateTime.UtcNow;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    /// <summary>
    /// Nama perintah kritis yang sedang menunggu konfirmasi.
    /// Null jika tidak ada perintah pending.
    /// </summary>
    public string? PendingConfirmationCommandName =>
        _pendingCriticalCommand == null ? null : GetCommandAlias(_pendingCriticalCommand.Command).ToUpperInvariant();

    public event EventHandler<VoiceCommandResult>? CommandRecognized;
    public event EventHandler<string>? RecognitionError;
    public event EventHandler<float>? VolumeChanged;

    public VoiceCommandService(
        IMavLinkService? mavLinkService,
        AISettings settings,
        IVoiceRecognitionService? voiceRecognitionService = null,
        ICameraService? cameraService = null,
        IPIAHistoryStore? historyStore = null,
        ISpeechService? speechService = null,
        ISarReasoningService? sarReasoning = null,
        ISarOperationsService? sarOperations = null,
        LoRaViewModel? loRaViewModel = null)
    {
        _mavLinkService = mavLinkService;
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _voiceRecognitionService = voiceRecognitionService;
        _cameraService = cameraService;
        _historyStore = historyStore;
        _speechService = speechService;
        _sarReasoning = sarReasoning;
        _sarOperations = sarOperations;
        _loRaViewModel = loRaViewModel;
        var configuredConfidence = _settings.VoiceCommand.ConfidenceThreshold;
        if (configuredConfidence >= 0.59 && configuredConfidence <= 0.61)
        {
            configuredConfidence = 0.45;
        }

        ConfidenceThreshold = (float)Math.Clamp(configuredConfidence, 0.3, 1.0);
        _commandAliases = BuildCommandAliases();

        if (_voiceRecognitionService != null)
        {
            _voiceRecognitionService.Language = string.IsNullOrWhiteSpace(_settings.VoiceCommand.Language)
                ? "id-ID"
                : _settings.VoiceCommand.Language;
            _voiceRecognitionService.CommandRecognized += OnRawVoiceCommandRecognized;
            _voiceRecognitionService.RecognitionError += OnVoiceEngineError;
            _voiceRecognitionService.VolumeChanged += OnVoiceEngineVolumeChanged;
        }
    }

    private void OnVoiceEngineVolumeChanged(object? sender, float volume)
    {
        VolumeChanged?.Invoke(this, volume);
    }

    public async Task StartListeningAsync()
    {
        if (!IsVoiceCommandEnabled)
        {
            _lastError = "Voice command dinonaktifkan di settings.";
            RecognitionError?.Invoke(this, "Voice command dinonaktifkan di settings.");
            return;
        }

        if (_voiceRecognitionService != null)
        {
            if (!_voiceRecognitionService.IsAvailable)
            {
                _lastError = _voiceRecognitionService.AvailabilityReason;
                RecognitionError?.Invoke(this, _voiceRecognitionService.AvailabilityReason);
                if (!ShouldAttemptStartForRuntimePermission(_voiceRecognitionService.AvailabilityReason))
                {
                    IsListening = false;
                    return;
                }
            }

            try
            {
                await _voiceRecognitionService.StartListeningAsync();
                IsListening = _voiceRecognitionService.IsListening;
                _lastError = null;
            }
            catch (Exception ex)
            {
                IsListening = false;
                _lastError = ex.Message;
                RecognitionError?.Invoke(this, $"Voice recognition gagal dijalankan: {ex.Message}");
            }
            return;
        }

        IsListening = false;
        _lastError = "Voice recognition engine belum terdaftar.";
        RecognitionError?.Invoke(this, "Voice recognition engine belum terdaftar.");
    }

    public Task StopListeningAsync()
    {
        _voiceRecognitionService?.StopListening();
        IsListening = false;
        return Task.CompletedTask;
    }

    public async Task<VoiceCommandResult> ProcessTextAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return EmitResult(new VoiceCommandResult
            {
                RawText = text ?? string.Empty,
                Message = "Perintah kosong.",
                IsValid = false,
                IsExecuted = false,
                Confidence = 0
            });
        }

        var normalized = Normalize(text);

        if (TryCancelPendingCommand(normalized, out var cancelMessage))
        {
            return EmitResult(new VoiceCommandResult
            {
                Command = VoiceCommand.Unknown,
                RawText = text,
                Confidence = 1f,
                IsValid = true,
                IsExecuted = false,
                Message = cancelMessage
            });
        }

        // ── Inline confirmation detection ─────────────────────────────────────
        // Operator bisa ucap "arm konfirmasi" atau "arm ya" dalam satu utterance
        // untuk langsung eksekusi tanpa perlu dua langkah.
        // Contoh: "arm konfirmasi" → langsung arm tanpa perlu ucap "konfirmasi" terpisah
        var pendingMessage = string.Empty;
        var isInlineConfirmed = TryExtractInlineConfirmedCommand(normalized, out var inlineCommand);
        var (command, confidence) = isInlineConfirmed
            ? (inlineCommand, 1f)
            : IsConfirmationText(normalized) &&
              TryGetPendingCommandForConfirmation(out var pendingCommand, out pendingMessage)
                ? (pendingCommand, 1f)
                : MatchCommand(normalized);

        if (command == VoiceCommand.Unknown || confidence < ConfidenceThreshold)
        {
            return EmitResult(new VoiceCommandResult
            {
                Command = VoiceCommand.Unknown,
                RawText = text,
                Confidence = confidence,
                IsValid = false,
                IsExecuted = false,
                Message = string.IsNullOrWhiteSpace(pendingMessage)
                    ? "Perintah tidak dikenali. Coba ulangi dengan kata kunci yang lebih jelas."
                    : pendingMessage
            });
        }

        // Confirmation OFF now means Non-Flight Only. It must never become a
        // bypass that executes flight commands or force-arms the aircraft.
        // Master switch: FlightCommandsEnabled=false => Non-Flight Only (blokir total).
        if (IsFlightCommand(command) && !_settings.VoiceCommand.FlightCommandsEnabled)
        {
            return EmitResult(new VoiceCommandResult
            {
                Command = command,
                RawText = text,
                Confidence = confidence,
                IsValid = false,
                IsExecuted = false,
                Message = "Perintah penerbangan diblokir pada mode Non-Flight Only. Aktifkan FLIGHT ENABLE terlebih dahulu."
            });
        }

        var validation = CommandValidator.Validate(
            command,
            _latestSnapshot,
            _mavLinkService?.IsConnected == true,
            _mavLinkService?.IsInPlaybackMode == true,
            !_settings.VoiceCommand.FlightCommandsEnabled);
        if (!validation.IsValid)
        {
            return EmitResult(new VoiceCommandResult
            {
                Command = command,
                RawText = text,
                Confidence = confidence,
                IsValid = false,
                IsExecuted = false,
                Message = validation.Message
            });
        }

        var executionText = normalized;
        if (RequiresCriticalConfirmation(command) &&
            (_settings.VoiceCommand.RequireCriticalConfirmation || IsNodeActuatorCommand(command)))
        {
            // Inline confirmation ("arm ya", "arm ok", dll) — bypass dua langkah
            // karena operator sudah menyertakan konfirmasi dalam satu utterance.
            if (isInlineConfirmed)
            {
                executionText = normalized;
            }
            else if (IsConfirmationText(normalized))
            {
                // Konfirmasi dua langkah dengan kata afirmatif ("yes", "ya", "ok", "konfirmasi", dll)
                executionText = _pendingCriticalCommand?.NormalizedText ?? normalized;
                if (!TryConfirmPendingCommand(command, out var confirmationError))
                {
                    return EmitResult(new VoiceCommandResult
                    {
                        Command = command,
                        RawText = text,
                        Confidence = confidence,
                        IsValid = false,
                        IsExecuted = false,
                        Message = confirmationError
                    });
                }
            }
            else if (_pendingCriticalCommand != null &&
                     _pendingCriticalCommand.ExpiresAtUtc > DateTime.UtcNow &&
                     _pendingCriticalCommand.Command == command)
            {
                // Operator menyebutkan kembali perintah kritis yang sedang pending
                // Contoh: pending ARM, operator ucap "arming" atau "arm" lagi -> konfirmasi diterima!
                executionText = _pendingCriticalCommand.NormalizedText ?? normalized;
                _pendingCriticalCommand = null;
            }
            else
            {
                // Belum ada konfirmasi — set pending dan minta konfirmasi
                _pendingCriticalCommand = new PendingCriticalCommand(command, normalized, DateTime.UtcNow + CriticalCommandConfirmationWindow);
                return EmitResult(new VoiceCommandResult
                {
                    Command = command,
                    RawText = text,
                    Confidence = confidence,
                    IsValid = true,
                    IsExecuted = false,
                    Message = BuildConfirmationPrompt(command)
                });
            }
        }

        var (isExecuted, executionMessage) = await ExecuteCommandAsync(command, executionText, ct);

        return EmitResult(new VoiceCommandResult
        {
            Command = command,
            RawText = text,
            Confidence = confidence,
            IsValid = true,
            IsExecuted = isExecuted,
            Message = executionMessage
        });
    }

    public void UpdateTelemetrySnapshot(TelemetrySnapshot snapshot)
    {
        _latestSnapshot = snapshot;
    }

    private bool IsVoiceCommandEnabled => _settings.VoiceCommand.Enabled;

    private static bool ShouldAttemptStartForRuntimePermission(string? availabilityReason)
    {
        if (string.IsNullOrWhiteSpace(availabilityReason))
        {
            return false;
        }

        return availabilityReason.Contains("izin", StringComparison.OrdinalIgnoreCase)
            || availabilityReason.Contains("permission", StringComparison.OrdinalIgnoreCase)
            || availabilityReason.Contains("mikrofon", StringComparison.OrdinalIgnoreCase)
            || availabilityReason.Contains("microphone", StringComparison.OrdinalIgnoreCase)
            || availabilityReason.Contains("RECORD_AUDIO", StringComparison.OrdinalIgnoreCase);
    }

    private void OnRawVoiceCommandRecognized(object sender, VoiceCommandEventArgs e)
    {
        _ = HandleRawVoiceInputAsync(e);
    }

    private void OnVoiceEngineError(object sender, string error)
    {
        IsListening = _voiceRecognitionService?.IsListening ?? false;
        _lastError = error;
        RecognitionError?.Invoke(this, error);
    }

    private async Task HandleRawVoiceInputAsync(VoiceCommandEventArgs e)
    {
        try
        {
            IsListening = _voiceRecognitionService?.IsListening ?? IsListening;
            await ProcessTextAsync(e.RawText);
        }
        catch (Exception ex)
        {
            RecognitionError?.Invoke(this, $"Gagal memproses voice input: {ex.Message}");
        }
    }

    private VoiceCommandResult EmitResult(VoiceCommandResult result)
    {
        result.Timestamp = DateTime.UtcNow;
        CommandRecognized?.Invoke(this, result);
        _ = PersistCommandAuditAsync(result);
        _ = AnnounceResultAsync(result);
        return result;
    }

    private async Task AnnounceResultAsync(VoiceCommandResult result)
    {
        if (_speechService == null || !_settings.VoiceCommand.Enabled || !IsListening)
        {
            return;
        }

        var feedbackText = BuildFeedbackText(result);
        if (string.IsNullOrWhiteSpace(feedbackText))
        {
            return;
        }

        try
        {
            await _speechService.SpeakAsync(feedbackText, interrupt: !result.IsExecuted);
        }
        catch
        {
        }
    }

    private static string BuildFeedbackText(VoiceCommandResult result)
    {
        if (result.IsExecuted)
        {
            return result.Message;
        }

        if (result.Command == VoiceCommand.Unknown)
        {
            return "Perintah tidak dikenali.";
        }

        return result.Message;
    }

    private async Task<(bool IsExecuted, string Message)> ExecuteCommandAsync(
        VoiceCommand command,
        string normalizedText,
        CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();

            if (command is VoiceCommand.Status or VoiceCommand.BatteryCheck or VoiceCommand.GpsCheck or VoiceCommand.AltitudeCheck or VoiceCommand.SpeedCheck
                or VoiceCommand.MissionStatus or VoiceCommand.WaypointStatus or VoiceCommand.CalibrationStatus)
            {
                return BuildTelemetryMessage(command);
            }

            if (command is VoiceCommand.SarSituationBrief or VoiceCommand.SarDeploymentStatus or
                VoiceCommand.SarCriticalNode or VoiceCommand.SarLastKnownPosition or VoiceCommand.SarSendIncidentReport)
            {
                if (_sarReasoning == null)
                    return (false, "SAR reasoning service belum tersedia.");
                var insight = _sarReasoning.Analyze(normalizedText);
                return (true, _sarReasoning.Format(insight));
            }

            if (command == VoiceCommand.SarLocateNode)
            {
                var nodeId = ExtractSarNodeId(normalizedText);
                if (nodeId <= 0) return (false, "Sebutkan target node, misalnya: cari Node 2.");
                var focused = _loRaViewModel?.RequestNodeFocus(nodeId) == true;
                return (focused, focused ? $"Peta difokuskan ke Node {nodeId}." : $"Posisi Node {nodeId} belum tersedia.");
            }

            if (command is VoiceCommand.SarActivateNodeBuzzer or VoiceCommand.SarSilenceNodeBuzzer)
            {
                var nodeId = ExtractSarNodeId(normalizedText);
                if (nodeId <= 0) return (false, "Sebutkan target node sebelum mengubah buzzer.");
                if (_loRaViewModel == null) return (false, "Kontrol node LoRa belum tersedia.");
                var turnOn = command == VoiceCommand.SarActivateNodeBuzzer;
                var changed = await _loRaViewModel.SetBuzzerStateAsync(nodeId, turnOn);
                return (changed, changed ? $"Perintah buzzer {(turnOn ? "ON" : "OFF")} dikirim ke Node {nodeId}." : $"Buzzer Node {nodeId} tidak siap.");
            }

            if (command == VoiceCommand.SarAcknowledgeIncident)
            {
                var nodeId = ExtractSarNodeId(normalizedText);
                var incident = _sarOperations?.GetSnapshot().Incidents
                    .Where(item => item.Status != SarIncidentStatus.Resolved && (nodeId <= 0 || item.NodeId == nodeId))
                    .OrderByDescending(item => item.Severity).FirstOrDefault();
                return incident != null && _sarOperations!.AcknowledgeIncident(incident.Id)
                    ? (true, $"Insiden {incident.Title} pada Node {incident.NodeId} telah diakui.")
                    : (false, "Tidak ada insiden aktif yang sesuai.");
            }

            if (command is VoiceCommand.TakePhoto or VoiceCommand.StartRecording or VoiceCommand.StopRecording or VoiceCommand.ZoomIn or VoiceCommand.ZoomOut)
            {
                return await ExecuteCameraCommandAsync(command);
            }

            if (command == VoiceCommand.SpeakTest)
            {
                if (_speechService == null)
                    return (false, "Speech service (TTS) belum tersedia untuk uji suara.");

                try
                {
                    await _speechService.InitializeAsync();
                    await _speechService.SpeakAsync(
                        "Halo komandan. Ini suara offline PIA Bahasa Indonesia. Sistem telemetri UAV dan jaringan LoRa siap siaga.",
                        interrupt: true);
                    return (true, "Uji suara dikirim ke speaker (TTS offline Bahasa Indonesia).");
                }
                catch (Exception ex)
                {
                    return (false, $"Uji suara gagal: {ex.Message}");
                }
            }

            if (_mavLinkService == null)
            {
                return (false, $"Perintah dikenali ({command}) tapi MAVLink service belum tersedia.");
            }

            switch (command)
            {
                case VoiceCommand.Arm:
                {
                    // Voice "arm" SELALU force-arm (param2=21196) untuk melewati
                    // pre-arm check autopilot (GPS/baterai/EKF/kompas). Keputusan
                    // operator: bypass cek GPS & baterai, tetap butuh koneksi +
                    // konfirmasi sesuai toggle CONFIRM.
                    var armed = await _mavLinkService.ForceArmAsync();
                    return (armed, armed ? "FORCE ARM command dikirim." : "Gagal mengirim FORCE ARM command.");
                }

                case VoiceCommand.ForceArm:
                {
                    var armed = await _mavLinkService.ForceArmAsync();
                    return (armed, armed ? "FORCE ARM command dikirim." : "Gagal mengirim FORCE ARM command.");
                }

                case VoiceCommand.Disarm:
                {
                    var disarmed = await _mavLinkService.ArmDisarmAsync(false);
                    return (disarmed, disarmed ? "DISARM command dikirim." : "Gagal mengirim DISARM command.");
                }

                case VoiceCommand.Takeoff:
                    await _mavLinkService.SendCommandAsync(Command.TAKE_OFF);
                    return (true, "TAKEOFF command dikirim.");

                case VoiceCommand.Land:
                    await _mavLinkService.SendCommandAsync(Command.LAND);
                    return (true, "LAND command dikirim.");

                case VoiceCommand.ReturnToLaunch:
                    await _mavLinkService.SendCommandAsync(Command.RTL);
                    return (true, "RTL command dikirim.");

                case VoiceCommand.PauseMission:
                    return (await _mavLinkService.PauseMissionAsync(), "Pause mission command dikirim.");

                case VoiceCommand.ResumeMission:
                    return (await _mavLinkService.ResumeMissionAsync(), "Resume mission command dikirim.");

                case VoiceCommand.StartMission:
                    return (await _mavLinkService.StartMissionAsync(), "Start mission command dikirim.");

                case VoiceCommand.EmergencyStop:
                {
                    var paused = await _mavLinkService.PauseMissionAsync();
                    await _mavLinkService.SendCommandAsync(Command.LAND);
                    return (true, paused
                        ? "Emergency stop: misi dipause dan LAND command dikirim."
                        : "Emergency stop: LAND command dikirim.");
                }

                case VoiceCommand.ModeStabilize:
                    return (await _mavLinkService.SetFlightModeAsync("Stabilize"), "Mode Stabilize dikirim.");

                case VoiceCommand.ModeLoiter:
                    return (await _mavLinkService.SetFlightModeAsync("Loiter"), "Mode Loiter dikirim.");

                case VoiceCommand.ModeAuto:
                    return (await _mavLinkService.SetFlightModeAsync("Auto"), "Mode Auto dikirim.");

                case VoiceCommand.ModeGuided:
                    return (await _mavLinkService.SetFlightModeAsync("Guided"), "Mode Guided dikirim.");

                case VoiceCommand.ModeCircle:
                    return (await _mavLinkService.SetFlightModeAsync("Circle"), "Mode Circle dikirim.");

                case VoiceCommand.ModeFollow:
                    return (await _mavLinkService.SetFlightModeAsync("Follow"), "Mode Follow dikirim.");

                case VoiceCommand.ModePoshold:
                    return (await _mavLinkService.SetFlightModeAsync("Poshold"), "Mode Poshold dikirim.");

                case VoiceCommand.ModeAcro:
                    return (await _mavLinkService.SetFlightModeAsync("Acro"), "Mode Acro dikirim.");

                case VoiceCommand.ModeQStabilize:
                    return (await _mavLinkService.SetFlightModeAsync("Q_STABILIZE"), "Mode Q_STABILIZE (VTOL) dikirim.");

                case VoiceCommand.ModeQHover:
                    return (await _mavLinkService.SetFlightModeAsync("Q_HOVER"), "Mode Q_HOVER (VTOL) dikirim.");

                case VoiceCommand.ModeQLoiter:
                    return (await _mavLinkService.SetFlightModeAsync("Q_LOITER"), "Mode Q_LOITER (VTOL) dikirim.");

                case VoiceCommand.ModeQLand:
                    return (await _mavLinkService.SetFlightModeAsync("Q_LAND"), "Mode Q_LAND (VTOL) dikirim.");

                case VoiceCommand.ModeQRtl:
                    return (await _mavLinkService.SetFlightModeAsync("Q_RTL"), "Mode Q_RTL (VTOL) dikirim.");

                case VoiceCommand.ModeQAcro:
                    return (await _mavLinkService.SetFlightModeAsync("Q_ACRO"), "Mode Q_ACRO (VTOL) dikirim.");

                case VoiceCommand.GoToWaypoint:
                {
                    var wp = (int)Math.Round(ExtractNumber(normalizedText), MidpointRounding.AwayFromZero);
                    if (wp <= 0)
                    {
                        return (false, "Waypoint belum disebutkan. Contoh: go to waypoint 3.");
                    }

                    return (await _mavLinkService.SetCurrentWaypointAsync(wp - 1), $"Perintah ke waypoint {wp} dikirim.");
                }

                case VoiceCommand.NextWaypoint:
                {
                    var wp = (int)Math.Round(ExtractNumber(normalizedText), MidpointRounding.AwayFromZero);
                    if (wp <= 1)
                    {
                        return (false, "Sebutkan waypoint target. Contoh: next waypoint 4.");
                    }

                    return (await _mavLinkService.SetCurrentWaypointAsync(wp - 1), $"Perintah lompat ke waypoint {wp} dikirim.");
                }

                case VoiceCommand.ClearMission:
                {
                    var cleared = await _mavLinkService.UploadMissionAsync(Array.Empty<WaypointData>());
                    return (cleared, cleared ? "Semua waypoint mission dihapus." : "Gagal menghapus mission.");
                }

                case VoiceCommand.HoldPosition:
                    return (await _mavLinkService.SetFlightModeAsync("Loiter"), "Hold position (Loiter) command dikirim.");

                case VoiceCommand.SetHome:
                {
                    await _mavLinkService.SendCommandLongAsync((int)WaypointCommand.DoSetHome, 1, 0, 0, 0, 0, 0, 0);
                    return (true, "Perintah set home ke posisi saat ini dikirim.");
                }

                case VoiceCommand.RequestLogs:
                {
                    await _mavLinkService.RequestParametersAsync();
                    return (true, "Permintaan data diagnostik dikirim (parameter refresh).");
                }

                case VoiceCommand.SetSpeed:
                {
                    var speed = ExtractNumber(normalizedText);
                    if (speed <= 0)
                    {
                        return (false, "Nilai kecepatan tidak valid. Contoh: speed 10.");
                    }

                    return (await _mavLinkService.ChangeSpeedAsync(0, speed), $"Perintah set speed {speed:0.##} m/s dikirim.");
                }

                case VoiceCommand.SetAltitude:
                {
                    var altitude = ExtractNumber(normalizedText);
                    if (altitude <= 0)
                    {
                        return (false, "Nilai altitude tidak valid. Contoh: altitude 50.");
                    }

                    await _mavLinkService.SendCommandAsync(Command.TAKE_OFF, altitude);
                    return (true, $"Perintah altitude target {altitude:0.##} m dikirim.");
                }

                case VoiceCommand.GimbalDown:
                    return await ExecuteGimbalServoAsync(1100, "Gimbal diarahkan ke bawah.");

                case VoiceCommand.GimbalForward:
                case VoiceCommand.CenterCamera:
                {
                    if (command == VoiceCommand.CenterCamera && _cameraService != null)
                    {
                        await _cameraService.SendCameraControlAsync(CameraControlCommand.Zoom, 1.0f);
                    }

                    return await ExecuteGimbalServoAsync(1500, command == VoiceCommand.CenterCamera
                        ? "Kamera di-center dan gimbal diarahkan ke depan."
                        : "Gimbal diarahkan ke depan.");
                }

                case VoiceCommand.GimbalUp:
                    return await ExecuteGimbalServoAsync(1900, "Gimbal diarahkan ke atas.");

                case VoiceCommand.EnableGeofence:
                {
                    var enabled = await _mavLinkService.SetParameterAsync("FENCE_ENABLE", 1);
                    return (enabled, enabled ? "Geofence diaktifkan." : "Gagal mengaktifkan geofence.");
                }

                case VoiceCommand.DisableGeofence:
                {
                    var disabled = await _mavLinkService.SetParameterAsync("FENCE_ENABLE", 0);
                    return (disabled, disabled ? "Geofence dinonaktifkan." : "Gagal menonaktifkan geofence.");
                }

                case VoiceCommand.Unknown:
                    return (false, "Perintah belum dikenali.");

                default:
                    return (false, $"Perintah {command} belum punya handler eksekusi internal. Tambahkan mapping di VoiceCommandService.");
            }
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            RecognitionError?.Invoke(this, ex.Message);
            return (false, $"Eksekusi gagal: {ex.Message}");
        }
    }

    private async Task<(bool IsExecuted, string Message)> ExecuteCameraCommandAsync(VoiceCommand command)
    {
        if (_cameraService == null)
        {
            return (false, "Camera service belum tersedia.");
        }

        return command switch
        {
            VoiceCommand.TakePhoto => await HandleTakePhotoAsync(),
            VoiceCommand.StartRecording => await HandleStartRecordingAsync(),
            VoiceCommand.StopRecording => await HandleStopRecordingAsync(),
            VoiceCommand.ZoomIn => await HandleZoomAsync(1.15f, "Zoom in dikirim."),
            VoiceCommand.ZoomOut => await HandleZoomAsync(0.85f, "Zoom out dikirim."),
            VoiceCommand.CenterCamera => await HandleCenterCameraAsync(),
            _ => (false, $"Command kamera {command} belum punya handler kamera.")
        };
    }

    private async Task<(bool IsExecuted, string Message)> HandleTakePhotoAsync()
    {
        var success = await _cameraService!.TakePictureAsync();
        return (success, success ? "Perintah ambil foto dikirim." : "Gagal mengambil foto.");
    }

    private async Task<(bool IsExecuted, string Message)> HandleStartRecordingAsync()
    {
        var started = await _cameraService!.StartRecordingAsync();
        return (started, started ? "Perekaman video dimulai." : "Gagal memulai perekaman.");
    }

    private async Task<(bool IsExecuted, string Message)> HandleStopRecordingAsync()
    {
        var stopped = await _cameraService!.StopRecordingAsync();
        return (stopped, stopped ? "Perekaman video dihentikan." : "Gagal menghentikan perekaman.");
    }

    private async Task<(bool IsExecuted, string Message)> HandleZoomAsync(float value, string successMessage)
    {
        await _cameraService!.SendCameraControlAsync(CameraControlCommand.Zoom, value);
        return (true, successMessage);
    }

    private async Task<(bool IsExecuted, string Message)> HandleCenterCameraAsync()
    {
        await _cameraService!.SendCameraControlAsync(CameraControlCommand.Zoom, 1.0f);
        return (true, "Zoom kamera direset ke tengah.");
    }

    private async Task<(bool IsExecuted, string Message)> ExecuteGimbalServoAsync(int pwm, string successMessage)
    {
        if (_mavLinkService == null)
        {
            return (false, "MAVLink service belum tersedia untuk gimbal control.");
        }

        var success = await _mavLinkService.SetServoAsync(9, pwm);
        return (success, success ? successMessage : "Gagal mengirim perintah gimbal.");
    }

    private (bool IsExecuted, string Message) BuildTelemetryMessage(VoiceCommand command)
    {
        if (_latestSnapshot == null)
        {
            return (false, "Data telemetry belum tersedia.");
        }

        return command switch
        {
            VoiceCommand.Status => (true,
                $"Status: mode {_latestSnapshot.FlightMode}, armed={_latestSnapshot.Armed}, " +
                $"battery {_latestSnapshot.BatteryPercent:0.#}%, GPS {_latestSnapshot.GpsSatellites} sat, " +
                $"alt {_latestSnapshot.Altitude:0.#} m, speed {_latestSnapshot.Speed:0.#} m/s."),
            VoiceCommand.BatteryCheck => (true,
                $"Battery {_latestSnapshot.BatteryPercent:0.#}% ({_latestSnapshot.BatteryVoltage:0.##}V)."),
            VoiceCommand.GpsCheck => (true,
                $"GPS: {_latestSnapshot.GpsSatellites} satelit, HDOP {_latestSnapshot.GpsHdop:0.##}."),
            VoiceCommand.AltitudeCheck => (true,
                $"Altitude saat ini {_latestSnapshot.Altitude:0.#} meter."),
            VoiceCommand.SpeedCheck => (true,
                $"Kecepatan saat ini {_latestSnapshot.Speed:0.#} m/s."),
            VoiceCommand.MissionStatus => (true,
                $"Misi: mode {_latestSnapshot.FlightMode}, waypoint saat ini {_latestSnapshot.MissionCurrentWaypoint}, " +
                $"total waypoint {_latestSnapshot.MissionTotalWaypoints}, armed={_latestSnapshot.Armed}."),
            VoiceCommand.WaypointStatus => (true,
                _latestSnapshot.MissionTotalWaypoints > 0
                    ? $"Waypoint aktif {_latestSnapshot.MissionCurrentWaypoint} dari {_latestSnapshot.MissionTotalWaypoints}."
                    : "Data waypoint belum tersedia. Pastikan mission sudah dimuat."),
            VoiceCommand.CalibrationStatus => (true,
                $"Status kalibrasi: compass1 {_latestSnapshot.CompassCalibrationProgress1}%, " +
                $"compass2 {_latestSnapshot.CompassCalibrationProgress2}%, " +
                $"GPS {_latestSnapshot.GpsSatellites} satelit. " +
                "Eksekusi kalibrasi hardware tetap harus lewat halaman Calibration."),
            _ => (false, "Perintah telemetry tidak dikenali.")
        };
    }

    private (VoiceCommand Command, float Confidence) MatchCommand(string normalizedText)
    {
        var bestCommand = VoiceCommand.Unknown;
        var bestScore = 0f;
        var bestAliasLength = 0;

        foreach (var (command, aliases) in _commandAliases)
        {
            foreach (var alias in aliases)
            {
                var normalizedAlias = Normalize(alias);
                var score = ComputeConfidence(normalizedText, normalizedAlias);
                var isTie = Math.Abs(score - bestScore) < 0.0001f;
                if (score > bestScore || (isTie && normalizedAlias.Length > bestAliasLength))
                {
                    bestScore = score;
                    bestCommand = command;
                    bestAliasLength = normalizedAlias.Length;
                }
            }
        }

        return (bestCommand, bestScore);
    }

    private static float ComputeConfidence(string input, string alias)
    {
        if (string.Equals(input, alias, StringComparison.Ordinal))
        {
            return 1.0f;
        }

        if (input.Contains(alias, StringComparison.Ordinal))
        {
            return 0.9f;
        }

        var inputWords = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var aliasWords = alias.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (aliasWords.Length > 0)
        {
            var matches = aliasWords.Count(aw => inputWords.Any(iw => iw == aw));
            var ratio = (float)matches / aliasWords.Length;
            var wordScore = 0.7f * ratio;

            if (wordScore >= 0.5f)
            {
                return wordScore;
            }
        }

        var distance = LevenshteinDistance(input, alias);
        var maxLen = Math.Max(input.Length, alias.Length);
        if (maxLen == 0)
        {
            return 0;
        }

        var similarity = 1f - ((float)distance / maxLen);
        return 0.8f * Math.Max(0, similarity);
    }

    private static int LevenshteinDistance(string source, string target)
    {
        if (source.Length == 0) return target.Length;
        if (target.Length == 0) return source.Length;

        var matrix = new int[source.Length + 1, target.Length + 1];

        for (var i = 0; i <= source.Length; i++) matrix[i, 0] = i;
        for (var j = 0; j <= target.Length; j++) matrix[0, j] = j;

        for (var i = 1; i <= source.Length; i++)
        {
            for (var j = 1; j <= target.Length; j++)
            {
                var cost = source[i - 1] == target[j - 1] ? 0 : 1;
                matrix[i, j] = Math.Min(
                    Math.Min(matrix[i - 1, j] + 1, matrix[i, j - 1] + 1),
                    matrix[i - 1, j - 1] + cost);
            }
        }

        return matrix[source.Length, target.Length];
    }

    private static float ExtractNumber(string text)
    {
        var match = Regex.Match(text, "(?<!\\d)(\\d+(?:[\\.,]\\d+)?)(?!\\d)");
        if (!match.Success)
        {
            return 0;
        }

        var valueText = match.Groups[1].Value.Replace(',', '.');
        return float.TryParse(valueText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;
    }

    /// <summary>
    /// Wake word opsional "PIA" (dan variannya). Perintah tetap bekerja tanpa wake word;
    /// bila operator mengucapkan "PIA, arm the drone" prefix ini di-strip dulu sehingga
    /// perintah dikenali seperti biasa. Ini juga membantu mengurangi command palsu.
    /// </summary>
    private static readonly string[] WakeWordPrefixes =
    {
        "hey pia", "halo pia", "hai pia", "ok pia", "oke pia", "pia arming",
        "pia", "tolong pia"
    };

    private static string StripWakeWord(string normalized)
    {
        if (string.IsNullOrEmpty(normalized)) return normalized;

        foreach (var wake in WakeWordPrefixes)
        {
            if (string.Equals(normalized, wake, StringComparison.Ordinal))
            {
                return "pia"; // hanya wake word — tetap kenali sebagai kata panggil
            }

            if (normalized.StartsWith(wake + " ", StringComparison.Ordinal))
            {
                return normalized[wake.Length..].Trim();
            }
        }

        return normalized;
    }

    private static string Normalize(string text)
    {
        var normalized = (text ?? string.Empty)
            .Trim()
            .ToLowerInvariant()
            .Replace('-', ' ')
            .Replace('_', ' ');

        while (normalized.Contains("  ", StringComparison.Ordinal))
        {
            normalized = normalized.Replace("  ", " ", StringComparison.Ordinal);
        }

        // Strip wake word opsional ("pia ...") sebelum matching.
        normalized = StripWakeWord(normalized);

        return normalized;
    }

    private bool TryCancelPendingCommand(string normalizedText, out string message)
    {
        message = string.Empty;
        if (!IsCancellationText(normalizedText))
        {
            return false;
        }

        if (_pendingCriticalCommand == null || _pendingCriticalCommand.ExpiresAtUtc <= DateTime.UtcNow)
        {
            _pendingCriticalCommand = null;
            message = "Tidak ada perintah kritis yang menunggu konfirmasi.";
            return true;
        }

        var pending = _pendingCriticalCommand.Command;
        _pendingCriticalCommand = null;
        message = $"Perintah kritis {pending} dibatalkan.";
        return true;
    }

    private bool TryConfirmPendingCommand(VoiceCommand command, out string message)
    {
        message = string.Empty;
        var pending = _pendingCriticalCommand;
        if (pending == null)
        {
            message = "Tidak ada perintah kritis yang menunggu konfirmasi.";
            return false;
        }

        if (pending.ExpiresAtUtc <= DateTime.UtcNow)
        {
            _pendingCriticalCommand = null;
            message = "Konfirmasi kedaluwarsa. Ulangi perintah kritis lalu konfirmasi lagi.";
            return false;
        }

        if (pending.Command != command)
        {
            message = $"Konfirmasi tidak cocok. Perintah yang menunggu konfirmasi: {pending.Command}.";
            return false;
        }

        _pendingCriticalCommand = null;
        return true;
    }

    private bool TryGetPendingCommandForConfirmation(out VoiceCommand command, out string message)
    {
        command = VoiceCommand.Unknown;
        message = string.Empty;

        var pending = _pendingCriticalCommand;
        if (pending == null)
        {
            message = "Tidak ada perintah kritis yang menunggu konfirmasi.";
            return false;
        }

        if (pending.ExpiresAtUtc <= DateTime.UtcNow)
        {
            _pendingCriticalCommand = null;
            message = "Konfirmasi kedaluwarsa. Ulangi perintah kritis lalu konfirmasi lagi.";
            return false;
        }

        command = pending.Command;
        return true;
    }

    private static bool RequiresCriticalConfirmation(VoiceCommand command)
        => IsFlightCommand(command) || IsNodeActuatorCommand(command);

    private static bool IsNodeActuatorCommand(VoiceCommand command) => command is
        VoiceCommand.SarActivateNodeBuzzer or VoiceCommand.SarSilenceNodeBuzzer;

    private static bool IsFlightCommand(VoiceCommand command)
    {
        return command is
            VoiceCommand.Arm or
            VoiceCommand.ForceArm or
            VoiceCommand.Disarm or
            VoiceCommand.Takeoff or
            VoiceCommand.Land or
            VoiceCommand.ReturnToLaunch or
            VoiceCommand.PauseMission or
            VoiceCommand.ResumeMission or
            VoiceCommand.EmergencyStop or
            VoiceCommand.SetAltitude or
            VoiceCommand.SetSpeed or
            VoiceCommand.ModeStabilize or
            VoiceCommand.ModeLoiter or
            VoiceCommand.ModeAuto or
            VoiceCommand.ModeGuided or
            VoiceCommand.ModeCircle or
            VoiceCommand.ModeFollow or
            VoiceCommand.ModePoshold or
            VoiceCommand.ModeAcro or
            VoiceCommand.ModeQStabilize or
            VoiceCommand.ModeQHover or
            VoiceCommand.ModeQLoiter or
            VoiceCommand.ModeQLand or
            VoiceCommand.ModeQRtl or
            VoiceCommand.ModeQAcro or
            VoiceCommand.StartMission or
            VoiceCommand.GoToWaypoint or
            VoiceCommand.NextWaypoint or
            VoiceCommand.ClearMission or
            VoiceCommand.HoldPosition or
            VoiceCommand.SetHome;
    }

    private static bool IsConfirmationText(string normalizedText)
    {
        if (string.IsNullOrWhiteSpace(normalizedText)) return false;

        // Kata konfirmasi eksplisit
        if (normalizedText.Contains("konfirmasi", StringComparison.Ordinal) ||
            normalizedText.Contains("confirm", StringComparison.Ordinal))
            return true;

        // Kata pendek yang natural dan cepat diucap — mengurangi latency konfirmasi
        var words = normalizedText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length <= 2)
        {
            var shortConfirm = new HashSet<string>(StringComparer.Ordinal)
            {
                "ya", "iya", "yes", "yep", "yeah", "ok", "oke", "lanjut", "lanjutkan",
                "execute", "jalankan", "eksekusi", "setuju", "approve", "benar", "betul",
                "siap", "gas", "gass"
            };
            if (words.Any(w => shortConfirm.Contains(w)))
                return true;
        }

        return false;
    }

    private static bool IsCancellationText(string normalizedText)
    {
        if (string.IsNullOrWhiteSpace(normalizedText)) return false;

        // Jangan batalkan perintah kamera/penerbangan yang memakai kata "stop"
        if (normalizedText.Contains("stop recording", StringComparison.Ordinal) ||
            normalizedText.Contains("emergency stop", StringComparison.Ordinal) ||
            normalizedText.Contains("stop video", StringComparison.Ordinal) ||
            normalizedText.Contains("stop rekam", StringComparison.Ordinal))
        {
            return false;
        }

        if (normalizedText.Contains("batal", StringComparison.Ordinal) ||
            normalizedText.Contains("cancel", StringComparison.Ordinal) ||
            normalizedText.Contains("abort", StringComparison.Ordinal))
            return true;

        var words = normalizedText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 1)
        {
            var singleWordCancel = new HashSet<string>(StringComparer.Ordinal)
            {
                "no", "tidak", "gak", "nggak", "jangan", "stop", "tolak", "reject"
            };
            if (singleWordCancel.Contains(words[0]))
                return true;
        }
        else if (words.Length == 2)
        {
            if (words[0] == "no" || words[0] == "tidak" || words[0] == "jangan")
                return true;
        }

        return false;
    }

    private static string BuildConfirmationPrompt(VoiceCommand command)
    {
        if (command == VoiceCommand.Arm)
        {
            return "Perintah kritis ARM dikenali. " +
                   "Ucapkan 'arming' lagi, atau cukup 'yes'/'no' ('ya'/'batal'/'konfirmasi') dalam 8 detik untuk eksekusi. " +
                   "Tip: Ucapkan 'arm yes' atau 'arm ya' untuk eksekusi langsung.";
        }

        return $"Perintah kritis {command} dikenali. " +
               $"Ucapkan 'yes', 'ya', 'konfirmasi', atau sebutkan '{GetCommandAlias(command)}' lagi dalam 8 detik untuk eksekusi. " +
               $"Tip: Ucapkan '{GetCommandAlias(command)} ya' sekaligus untuk eksekusi langsung. " +
               $"Ucapkan 'no' atau 'batal' untuk membatalkan.";
    }

    private static string GetCommandAlias(VoiceCommand command) => command switch
    {
        VoiceCommand.Arm          => "arm",
        VoiceCommand.Disarm       => "disarm",
        VoiceCommand.Takeoff      => "takeoff",
        VoiceCommand.Land         => "land",
        VoiceCommand.ReturnToLaunch => "return",
        VoiceCommand.StartMission => "mulai misi",
        _                         => command.ToString().ToLowerInvariant()
    };

    /// <summary>
    /// Deteksi inline confirmation — perintah + konfirmasi dalam satu utterance.
    /// Contoh: "arm ya", "arm konfirmasi", "arm sekarang", "takeoff oke"
    /// Ini memungkinkan eksekusi dalam 1 utterance (~1-2 detik) tanpa perlu dua langkah.
    /// </summary>
    private bool TryExtractInlineConfirmedCommand(string normalized, out VoiceCommand command)
    {
        command = VoiceCommand.Unknown;

        // Hanya untuk perintah kritis yang butuh konfirmasi
        var criticalAliasMap = new Dictionary<string, VoiceCommand>(StringComparer.Ordinal)
        {
            ["arm"]    = VoiceCommand.Arm,
            ["arming"] = VoiceCommand.Arm,
            ["arm drone"] = VoiceCommand.Arm,
            ["arem"]   = VoiceCommand.Arm,
            ["arem drone"] = VoiceCommand.Arm,
            ["arem motor"] = VoiceCommand.Arm,
            ["arm the drone"] = VoiceCommand.Arm,
            ["aktifkan motor"] = VoiceCommand.Arm,
            ["nyalakan motor"] = VoiceCommand.Arm,
            ["siapkan motor"] = VoiceCommand.Arm,
            ["disarm"] = VoiceCommand.Disarm,
            ["matikan motor"] = VoiceCommand.Disarm,
            ["takeoff"] = VoiceCommand.Takeoff,
            ["take off"] = VoiceCommand.Takeoff,
            ["terbang"] = VoiceCommand.Takeoff,
            ["land"] = VoiceCommand.Land,
            ["landing"] = VoiceCommand.Land,
            ["return"] = VoiceCommand.ReturnToLaunch,
            ["kembali"] = VoiceCommand.ReturnToLaunch,
            ["rtl"] = VoiceCommand.ReturnToLaunch,
            ["mulai misi"] = VoiceCommand.StartMission,
            ["start mission"] = VoiceCommand.StartMission,
        };

        var confirmSuffixes = new HashSet<string>(StringComparer.Ordinal)
        {
            "ya", "iya", "yes", "yep", "yeah", "ok", "oke", "konfirmasi", "confirm",
            "lanjut", "lanjutkan", "jalankan", "execute", "eksekusi", "setuju", "approve",
            "sekarang", "now", "benar", "betul", "siap", "gas", "gass"
        };

        foreach (var (alias, cmd) in criticalAliasMap)
        {
            if (!normalized.StartsWith(alias, StringComparison.Ordinal)) continue;

            var remainder = normalized[alias.Length..].Trim();
            if (string.IsNullOrEmpty(remainder)) continue;

            if (confirmSuffixes.Contains(remainder))
            {
                command = cmd;
                return true;
            }
        }

        return false;
    }

    private static Dictionary<VoiceCommand, string[]> BuildCommandAliases()
    {
        return new Dictionary<VoiceCommand, string[]>
        {
            // ARM — tambah alias pendek untuk pengucapan cepat
            // Vosk Bahasa Indonesia sering mengenali "arm" sebagai "arem" / "arem drone",
            // sehingga ejaan fonetik ini wajib terdaftar agar perintah ARM benar-benar tertangkap.
            [VoiceCommand.Arm] = new[]
            {
                "arm", "arm drone", "arming", "arm sekarang",
                "arem", "arem drone", "arem motor", "areem", "areem drone",
                "arm the drone", "arm dron", "the drone arm",
                "aktifkan motor", "aktifkan mesin",
                "nyalakan motor", "nyalakan mesin",
                "siapkan motor", "hidupkan motor",
                "motor on", "on motor"
            },
            [VoiceCommand.ForceArm] = new[]
            {
                "force arm", "force arm drone",
                "paksa arm", "paksa arming", "paksa aktifkan motor"
            },
            // DISARM — alias pendek
            [VoiceCommand.Disarm] = new[]
            {
                "disarm", "disarm drone", "disarm sekarang",
                "disarem", "disarem drone",
                "matikan motor", "matikan mesin",
                "nonaktifkan motor", "nonaktifkan mesin",
                "motor off", "off motor"
            },
            // TAKEOFF — tambah alias natural Bahasa Indonesia
            [VoiceCommand.Takeoff] = new[]
            {
                "takeoff", "take off", "lepas landas", "terbang",
                "naik", "terbang sekarang", "angkat"
            },
            // LAND
            [VoiceCommand.Land] = new[]
            {
                "land", "landing", "mendarat",
                "turun", "pendaratan", "land sekarang"
            },
            // RTL
            [VoiceCommand.ReturnToLaunch] = new[]
            {
                "rtl", "return to launch", "return",
                "pulang", "kembali home", "kembali",
                "balik", "balik home"
            },
            [VoiceCommand.PauseMission] = new[] { "pause", "pause mission", "hentikan misi sementara", "tahan" },
            [VoiceCommand.ResumeMission] = new[] { "resume", "resume mission", "lanjutkan misi", "lanjut misi" },
            [VoiceCommand.EmergencyStop] = new[] { "emergency stop", "berhenti darurat", "stop darurat", "emergency" },
            [VoiceCommand.SetAltitude] = new[] { "set altitude", "altitude", "ketinggian" },
            [VoiceCommand.SetSpeed] = new[] { "set speed", "speed", "kecepatan" },
            [VoiceCommand.ModeStabilize] = new[] { "stabilize", "mode stabilize" },
            [VoiceCommand.ModeLoiter] = new[] { "loiter", "mode loiter" },
            [VoiceCommand.ModeAuto] = new[] { "auto", "mode auto" },
            [VoiceCommand.ModeGuided] = new[] { "guided", "mode guided" },
            [VoiceCommand.ModeCircle] = new[] { "circle", "mode circle" },
            [VoiceCommand.ModeFollow] = new[] { "follow", "mode follow" },
            [VoiceCommand.ModePoshold] = new[] { "poshold", "position hold" },
            [VoiceCommand.ModeAcro] = new[] { "acro", "mode acro" },
            // QuadPlane / VTOL (ArduPlane) — mode "q" untuk hybrid VTOL
            [VoiceCommand.ModeQStabilize] = new[] { "qstabilize", "q stabilize", "quad stabilize", "mode qstabilize" },
            [VoiceCommand.ModeQHover] = new[] { "qhover", "q hover", "quad hover", "hover vtol", "mode qhover" },
            [VoiceCommand.ModeQLoiter] = new[] { "qloiter", "q loiter", "quad loiter", "mode qloiter" },
            [VoiceCommand.ModeQLand] = new[] { "qland", "q land", "quad land", "mendarat vtol", "mode qland" },
            [VoiceCommand.ModeQRtl] = new[] { "qrtl", "q rtl", "quad rtl", "pulang vtol", "mode qrtl" },
            [VoiceCommand.ModeQAcro] = new[] { "qacro", "q acro", "quad acro", "mode qacro" },
            [VoiceCommand.StartMission] = new[] { "start mission", "mulai misi" },
            [VoiceCommand.GoToWaypoint] = new[] { "go to waypoint", "ke waypoint", "waypoint" },
            [VoiceCommand.NextWaypoint] = new[] { "next waypoint", "waypoint berikutnya" },
            [VoiceCommand.ClearMission] = new[] { "clear mission", "hapus misi" },
            [VoiceCommand.HoldPosition] = new[] { "hold position", "tahan posisi", "hover disini" },
            [VoiceCommand.SetHome] = new[] { "set home", "set home here", "jadikan home disini" },
            [VoiceCommand.RequestLogs] = new[] { "request logs", "ambil log", "minta log", "diagnostic logs" },
            [VoiceCommand.TakePhoto] = new[] { "take photo", "ambil foto", "foto", "capture", "screenshot kamera", "ambil gambar" },
            [VoiceCommand.StartRecording] = new[] { "start recording", "mulai rekam", "rekam video", "mulai video", "record video" },
            [VoiceCommand.StopRecording] = new[] { "stop recording", "stop rekam", "berhenti rekam", "stop video", "hentikan video" },
            [VoiceCommand.ZoomIn] = new[] { "zoom in", "perbesar", "perbesar kamera", "zoom masuk" },
            [VoiceCommand.ZoomOut] = new[] { "zoom out", "perkecil", "perkecil kamera", "zoom keluar" },
            [VoiceCommand.CenterCamera] = new[] { "center camera", "tengah kamera", "reset kamera", "reset zoom", "kamera tengah" },
            [VoiceCommand.Status] = new[] { "status", "status drone" },
            [VoiceCommand.BatteryCheck] = new[] { "battery", "cek baterai", "status baterai" },
            [VoiceCommand.GpsCheck] = new[] { "gps", "cek gps", "status gps" },
            [VoiceCommand.AltitudeCheck] = new[] { "cek altitude", "cek ketinggian" },
            [VoiceCommand.SpeedCheck] = new[] { "cek speed", "cek kecepatan" },
            [VoiceCommand.MissionStatus] = new[] { "status misi", "mission status", "misi aktif" },
            [VoiceCommand.WaypointStatus] = new[] { "status waypoint", "berapa waypoint", "waypoint status" },
            [VoiceCommand.CalibrationStatus] = new[] { "status kalibrasi", "calibration status", "status prearm" },
            [VoiceCommand.GimbalDown] = new[] { "gimbal down", "kamera bawah" },
            [VoiceCommand.GimbalUp] = new[] { "gimbal up", "kamera atas" },
            [VoiceCommand.GimbalForward] = new[] { "gimbal forward", "kamera depan" },
            [VoiceCommand.EnableGeofence] = new[] { "enable geofence", "aktifkan geofence" },
            [VoiceCommand.DisableGeofence] = new[] { "disable geofence", "matikan geofence" },
            [VoiceCommand.SarSituationBrief] = new[] { "ringkas situasi sar", "situasi sar", "sar situation", "status sar" },
            [VoiceCommand.SarDeploymentStatus] = new[] { "status deployment", "status payload", "payload sudah jatuh", "deployment payload" },
            [VoiceCommand.SarCriticalNode] = new[] { "node paling kritis", "node mana paling kritis", "prioritas sar", "tindakan sar" },
            [VoiceCommand.SarLocateNode] = new[] { "cari node", "fokus node", "lokasi node" },
            [VoiceCommand.SarActivateNodeBuzzer] = new[] { "aktifkan buzzer node", "nyalakan buzzer node" },
            [VoiceCommand.SarSilenceNodeBuzzer] = new[] { "matikan buzzer node", "nonaktifkan buzzer node" },
            [VoiceCommand.SarAcknowledgeIncident] = new[] { "akui insiden", "acknowledge incident", "terima insiden" },
            [VoiceCommand.SarSendIncidentReport] = new[] { "buat laporan sar", "kirim laporan insiden", "laporan situasi sar" },
            [VoiceCommand.SarLastKnownPosition] = new[] { "posisi terakhir node", "last known position" },
            // Uji suara TTS offline Bahasa Indonesia
            [VoiceCommand.SpeakTest] = new[] { "tes suara", "uji suara", "test suara", "tes tts", "uji tts", "test voice" }
        };
    }

    private static int ExtractSarNodeId(string text)
    {
        var match = Regex.Match(text ?? string.Empty, @"(?:node|tx)\s*(\d+)", RegexOptions.IgnoreCase);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var numeric)) return numeric;
        if (text.Contains("node satu", StringComparison.Ordinal)) return 1;
        if (text.Contains("node dua", StringComparison.Ordinal)) return 2;
        if (text.Contains("node tiga", StringComparison.Ordinal)) return 3;
        return 0;
    }

    private async Task PersistCommandAuditAsync(VoiceCommandResult result)
    {
        if (_historyStore == null)
        {
            return;
        }

        try
        {
            await _historyStore.SaveCommandAuditEntryAsync(new CommandAuditEntry
            {
                Timestamp = result.Timestamp,
                InputText = result.RawText,
                Command = result.Command,
                Confidence = result.Confidence,
                IsValid = result.IsValid,
                IsExecuted = result.IsExecuted,
                ResultMessage = result.Message,
                Source = IsListening ? "voice" : "text",
                Domain = result.Command.ToString().StartsWith("Sar", StringComparison.Ordinal) ? "SAR" : "UAV",
                Target = ExtractSarNodeId(result.RawText) is var nodeId && nodeId > 0 ? $"Node {nodeId}" : result.Command.ToString(),
                EvidenceSource = "operator_input+runtime_state",
                ConfirmationState = RequiresCriticalConfirmation(result.Command)
                    ? result.IsExecuted ? "confirmed" : result.IsValid ? "pending" : "rejected"
                    : "not_required",
                AuthorityMode = _settings.VoiceCommand.RequireCriticalConfirmation ? "ConfirmBeforeFlight" : "NonFlightOnly"
            });
        }
        catch
        {
        }
    }
}

internal sealed record PendingCriticalCommand(VoiceCommand Command, string NormalizedText, DateTime ExpiresAtUtc);

internal static class CommandValidator
{
    public static CommandValidationResult Validate(
        VoiceCommand command,
        TelemetrySnapshot? snapshot,
        bool isConnected,
        bool isPlaybackMode,
        bool bypassSafetyGates)
    {
        if (RequiresConnection(command) && !isConnected)
        {
            return new CommandValidationResult(false, "Koneksi MAVLink tidak aktif.");
        }

        if (isPlaybackMode && IsVehicleActuationCommand(command))
        {
            return new CommandValidationResult(false, "PIA safety gate: command kendaraan ditolak saat TLOG playback aktif.");
        }

        if (bypassSafetyGates)
        {
            return new CommandValidationResult(true, "Valid");
        }

        if (RequiresTelemetrySnapshot(command) && snapshot == null)
        {
            return new CommandValidationResult(false, "PIA safety gate: telemetry kendaraan belum tersedia untuk command ini.");
        }

        snapshot ??= new TelemetrySnapshot();

        return command switch
        {
            // Voice ARM kini SELALU force-arm (param2=21196), jadi cek GPS &
            // baterai sengaja dilewati. Autopilot tetap menerapkan safety-nya
            // sendiri; force-arm memang dimaksudkan untuk menembus pre-arm check.
            VoiceCommand.Disarm when snapshot.Altitude > 2 => new CommandValidationResult(false, "PIA safety gate: DISARM ditolak karena ketinggian > 2m."),
            VoiceCommand.Takeoff when !snapshot.Armed => new CommandValidationResult(false, "PIA safety gate: takeoff ditolak karena drone belum ARM."),
            VoiceCommand.Takeoff when snapshot.BatteryPercent <= 20 => new CommandValidationResult(false, "PIA safety gate: takeoff ditolak karena baterai <= 20%."),
            VoiceCommand.StartMission when !snapshot.Armed => new CommandValidationResult(false, "PIA safety gate: start mission ditolak karena drone belum ARM."),
            VoiceCommand.ModeAuto when !snapshot.Armed => new CommandValidationResult(false, "PIA safety gate: mode AUTO ditolak karena drone belum ARM."),
            _ => new CommandValidationResult(true, "Valid")
        };
    }

    private static bool RequiresConnection(VoiceCommand command)
    {
        return command is not VoiceCommand.Status
            and not VoiceCommand.BatteryCheck
            and not VoiceCommand.GpsCheck
            and not VoiceCommand.AltitudeCheck
            and not VoiceCommand.SpeedCheck
            and not VoiceCommand.MissionStatus
            and not VoiceCommand.WaypointStatus
            and not VoiceCommand.CalibrationStatus
            and not VoiceCommand.TakePhoto
            and not VoiceCommand.StartRecording
            and not VoiceCommand.StopRecording
            and not VoiceCommand.ZoomIn
            and not VoiceCommand.ZoomOut
            and not VoiceCommand.Unknown;
    }

    private static bool RequiresTelemetrySnapshot(VoiceCommand command)
    {
        return command is VoiceCommand.Arm
            or VoiceCommand.ForceArm
            or VoiceCommand.Takeoff
            or VoiceCommand.StartMission
            or VoiceCommand.ModeAuto
            or VoiceCommand.GoToWaypoint
            or VoiceCommand.NextWaypoint
            or VoiceCommand.SetHome
            or VoiceCommand.SetAltitude
            or VoiceCommand.SetSpeed;
    }

    private static bool IsVehicleActuationCommand(VoiceCommand command)
    {
        return RequiresConnection(command);
    }
}

internal readonly record struct CommandValidationResult(bool IsValid, string Message);
