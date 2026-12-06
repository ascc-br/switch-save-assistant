using System.Diagnostics;

namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Machine-wide cooperative guard on Windows. Acquisition never waits. All callers
/// execute synchronously on the owning thread; the mutex must be released on that thread.
/// An abandoned mutex is acquired normally, but does not certify disk state: the executor
/// must still scan journals and workspaces under the guard before modifying a save.</summary>
internal static class NxEmuSyncOperationGuard
{
    internal static string MutexName => OperatingSystem.IsWindows()
        ? @"Global\SwitchSaveAssistant.NxEmuSync.v1" : "SwitchSaveAssistant.NxEmuSync.v1";

    internal static IDisposable Acquire()
    {
        var mutex = new Mutex(false, MutexName);
        try
        {
            bool acquired;
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new InvalidOperationException("Another SSA NxEmu transfer or recovery is in progress.");
            return new Lease(mutex);
        }
        catch { mutex.Dispose(); throw; }
    }

    internal static bool IsEmulatorRunning()
    {
        var processes = Process.GetProcessesByName("NxEmu");
        try { return processes.Length != 0; }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    internal static void RequireStopped(Func<bool> isRunning)
    {
        if (isRunning()) throw new InvalidOperationException("Close NxEmu before transferring or restoring saves.");
    }

    private sealed class Lease(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            try { mutex.ReleaseMutex(); }
            finally { mutex.Dispose(); }
        }
    }
}
