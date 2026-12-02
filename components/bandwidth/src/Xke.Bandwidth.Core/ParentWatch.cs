using System.Diagnostics;

namespace Xke.Bandwidth;

/// <summary>Disposable parent-death observer. It never changes addresses or reads XKE account data.</summary>
public static class ParentWatch
{
    public static async Task WaitForExitAsync(int pid, long expectedStartUtcTicks, CancellationToken token)
    {
        try {
            using var parent = Process.GetProcessById(pid);
            if (parent.StartTime.ToUniversalTime().Ticks != expectedStartUtcTicks) return;
            await parent.WaitForExitAsync(token).ConfigureAwait(false);
        } catch (ArgumentException) { } // Already exited. PID reuse is checked above.
    }
}
