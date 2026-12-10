using Chat.Protocol;

namespace Chat.Server.FileTransfer;

/// <summary>
/// Timeout policy for the dedicated file-transfer channel (M6-T2c, D4).
///
/// The M3-T4 listener applied a single 30-second deadline to the ENTIRE
/// connection, which kills any 100 MiB attachment transfer on a real
/// network. M6-T2c separates the phases:
///
/// - Control phase (TLS handshake + token frame + kind frame +
///   redemption + initial status): bounded by
///   <see cref="FileTransferLimits.ControlPhaseTimeout"/> (30 s).
/// - Payload phase: bounded by an IDLE timeout
///   (<see cref="FileTransferLimits.PayloadIdleTimeout"/>, 60 s with
///   no progress) AND a TOTAL budget
///   (<see cref="FileTransferLimits.PayloadTotalTimeout"/>, default
///   75 minutes, configurable via CHATAPP_TRANSFER_TOTAL_BUDGET_MINUTES).
///   Progress resets ONLY the idle deadline — never the total budget —
///   so a slow-but-active transfer survives while a stalled one is
///   reaped deterministically.
///
/// All timers are created from linked
/// <see cref="System.Threading.CancellationTokenSource"/> instances
/// owned by the connection handler, so they are disposed with the
/// connection and never leak background timers.
/// </summary>
public sealed class TransferTimeoutPolicy
{
    /// <summary>Control-phase budget (handshake + token + kind + status).</summary>
    public TimeSpan ControlPhase { get; init; }
        = FileTransferLimits.ControlPhaseTimeout;

    /// <summary>Payload idle budget: abort when no bytes arrive for this long.</summary>
    public TimeSpan PayloadIdle { get; init; }
        = FileTransferLimits.PayloadIdleTimeout;

    /// <summary>Payload total budget: absolute ceiling for the payload phase.</summary>
    public TimeSpan PayloadTotal { get; init; }
        = FileTransferLimits.PayloadTotalTimeout;

    /// <summary>
    /// Reads the policy from the environment. CHATAPP_TRANSFER_TOTAL_BUDGET_MINUTES
    /// overrides the payload total budget (values below 1 minute are
    /// ignored so a typo can never disable the ceiling).
    /// </summary>
    public static TransferTimeoutPolicy FromEnvironment()
    {
        TimeSpan total = FileTransferLimits.PayloadTotalTimeout;

        string? raw = Environment.GetEnvironmentVariable(
            "CHATAPP_TRANSFER_TOTAL_BUDGET_MINUTES");

        if (double.TryParse(raw, out double minutes) &&
            minutes >= 1.0 &&
            minutes <= 24.0 * 60.0)
        {
            total = TimeSpan.FromMinutes(minutes);
        }

        return new TransferTimeoutPolicy { PayloadTotal = total };
    }
}
