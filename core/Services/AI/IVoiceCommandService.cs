using System;
using System.Threading;
using System.Threading.Tasks;
using Pigeon_Uno.Core.Models.AI;

namespace Pigeon_Uno.Core.Services.AI;

public interface IVoiceCommandService
{
    bool IsAvailable { get; }
    bool IsTextCommandAvailable { get; }
    bool IsListening { get; }
    float ConfidenceThreshold { get; set; }
    string AvailabilityReason { get; }
    string? LastError { get; }
    TimeSpan? PendingConfirmationTimeRemaining { get; }
    string? PendingConfirmationCommandName { get; }

    event EventHandler<VoiceCommandResult>? CommandRecognized;
    event EventHandler<string>? RecognitionError;
    event EventHandler<float>? VolumeChanged;

    Task StartListeningAsync();
    Task StopListeningAsync();
    Task<VoiceCommandResult> ProcessTextAsync(string text, CancellationToken ct = default);

    void UpdateTelemetrySnapshot(TelemetrySnapshot snapshot);
}
