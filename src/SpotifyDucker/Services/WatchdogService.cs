using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SpotifyDucker.Audio;

namespace SpotifyDucker.Services;

/// <summary>
/// Spawns a tiny 0%-CPU watchdog helper (`SpotifyDucker.exe --watchdog &lt;pid&gt; &lt;eventName&gt;`)
/// that waits in the Windows kernel for the main process to exit.
/// If the main process is hard-killed (Task Manager End Task / crash) without signaling clean exit,
/// the watchdog immediately restores Spotify's Windows Volume Mixer back to 100%.
/// </summary>
public sealed class WatchdogService : IDisposable
{
    public const string WatchdogArg = "--watchdog";
    private const uint SYNCHRONIZE = 0x00100000;

    private readonly EventWaitHandle _cleanExitEvent;
    private bool _disposed;

    private WatchdogService(EventWaitHandle cleanExitEvent)
    {
        _cleanExitEvent = cleanExitEvent;
    }

    public static WatchdogService? StartForCurrentProcess()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                return null;

            int pid = Environment.ProcessId;
            string eventName = $@"Local\SpotifyDucker_CleanExit_{pid}_{Guid.NewGuid():N}";
            var cleanExitEvent = new EventWaitHandle(initialState: false, EventResetMode.ManualReset, eventName);

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"{WatchdogArg} {pid} {eventName}",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            Process? proc = Process.Start(psi);
            if (proc is null)
            {
                cleanExitEvent.Dispose();
                return null;
            }

            proc.Dispose();
            return new WatchdogService(cleanExitEvent);
        }
        catch
        {
            return null;
        }
    }

    public void SignalCleanExit()
    {
        if (_disposed) return;
        try { _cleanExitEvent.Set(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cleanExitEvent.Set(); } catch { }
        try { _cleanExitEvent.Dispose(); } catch { }
    }

    /// <summary>
    /// Entry point for the `--watchdog` helper process (runs without loading WPF).
    /// </summary>
    public static int RunWatchdog(string[] args)
    {
        if (args.Length < 3 || !int.TryParse(args[1], out int parentPid) || parentPid <= 0)
            return 0;

        string cleanExitEventName = args[2];
        if (string.IsNullOrWhiteSpace(cleanExitEventName))
            return 0;

        EventWaitHandle? cleanExitEvent = null;
        ProcessWaitHandle? parentWaitHandle = null;

        try
        {
            try
            {
                cleanExitEvent = EventWaitHandle.OpenExisting(cleanExitEventName);
            }
            catch
            {
                // Parent already exited and disposed the event before watchdog attached
                return 0;
            }

            IntPtr hParent = OpenProcess(SYNCHRONIZE, false, (uint)parentPid);
            if (hParent == IntPtr.Zero)
            {
                // Parent already gone: restore Spotify to 100% if clean exit was never signaled
                if (!cleanExitEvent.WaitOne(0))
                {
                    RestoreSpotifyTo100();
                }
                return 0;
            }

            parentWaitHandle = new ProcessWaitHandle(hParent);

            // Kernel wait (0% CPU) until either clean exit is signaled or parent process terminates
            int signaledIndex = WaitHandle.WaitAny([cleanExitEvent, parentWaitHandle]);
            if (signaledIndex == 1 && !cleanExitEvent.WaitOne(0))
            {
                // Parent was hard-killed (e.g. Task Manager End Task) or crashed!
                RestoreSpotifyTo100();
            }
        }
        catch
        {
        }
        finally
        {
            parentWaitHandle?.Dispose();
            cleanExitEvent?.Dispose();
        }

        return 0;
    }

    private static void RestoreSpotifyTo100()
    {
        try
        {
            var audioBackend = new WasapiAudioBackend();
            bool restored = audioBackend.SetSpotifyVolume(1.0f);
            if (restored)
            {
                new FileDuckRecoveryStore().Clear();
            }
        }
        catch
        {
        }
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(IntPtr nativeHandle)
        {
            SafeWaitHandle = new SafeWaitHandle(nativeHandle, ownsHandle: true);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
}
