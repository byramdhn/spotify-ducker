using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using SpotifyDucker.Models;

namespace SpotifyDucker.Audio;

public interface IAudioSessionBackend
{
    IReadOnlyList<AudioSessionInfo> GetSessions();
    bool SetSpotifyVolume(float volume);
}

public sealed class WasapiAudioBackend : IAudioSessionBackend
{
    private readonly ConcurrentDictionary<int, (string Name, long Tick)> _processNameCache = new();
    private static readonly Guid AppEventContext = new("9E8F6B41-7C91-4B3D-8D51-2A0F5C1E4B9A");

    public IReadOnlyList<AudioSessionInfo> GetSessions()
    {
        var results = new List<AudioSessionInfo>();

        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? devices = null;

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            int hr = enumerator.EnumAudioEndpoints(EDataFlow.eRender, CoreAudioGuids.DEVICE_STATE_ACTIVE, out devices);
            if (hr != 0 || devices is null)
                return results;

            if (devices.GetCount(out uint deviceCount) != 0)
                return results;

            for (uint d = 0; d < deviceCount; d++)
            {
                IMMDevice? device = null;
                IAudioSessionManager2? sessionManager = null;
                IAudioSessionEnumerator? sessionEnum = null;

                try
                {
                    if (devices.Item(d, out device) != 0 || device is null)
                        continue;

                    Guid iid = CoreAudioGuids.IID_IAudioSessionManager2;
                    if (device.Activate(ref iid, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object mgrObj) != 0)
                        continue;

                    sessionManager = mgrObj as IAudioSessionManager2;
                    if (sessionManager is null)
                        continue;

                    if (sessionManager.GetSessionEnumerator(out sessionEnum) != 0 || sessionEnum is null)
                        continue;

                    if (sessionEnum.GetCount(out int count) != 0)
                        continue;

                    for (int i = 0; i < count; i++)
                    {
                        IAudioSessionControl? ctrl = null;
                        try
                        {
                            if (sessionEnum.GetSession(i, out ctrl) != 0 || ctrl is null)
                                continue;

                            if (ctrl is not IAudioSessionControl2 ctrl2)
                                continue;

                            // Skip Windows system sounds session
                            if (ctrl2.IsSystemSoundsSession() == 0)
                                continue;

                            if (ctrl2.GetState(out AudioSessionState state) != 0)
                                continue;

                            if (state == AudioSessionState.Expired)
                                continue;

                            ctrl2.GetProcessId(out uint pidUint);
                            int pid = (int)pidUint;
                            if (pid <= 0)
                                continue;

                            ctrl2.GetSessionIdentifier(out string sessionId);
                            string procName = ResolveProcessName(pid, sessionId);
                            if (string.IsNullOrEmpty(procName))
                                continue;

                            ctrl2.GetDisplayName(out string rawDisplayName);
                            string displayName = CleanDisplayName(rawDisplayName, procName);

                            float peak = 0f;
                            if (ctrl is IAudioMeterInformation meter)
                            {
                                meter.GetPeakValue(out peak);
                            }

                            float volume = 1f;
                            bool muted = false;
                            if (ctrl is ISimpleAudioVolume simpleVol)
                            {
                                simpleVol.GetMasterVolume(out volume);
                                simpleVol.GetMute(out muted);
                            }

                            bool isSpotify = AppSettings.IsSpotifyProcess(procName);

                            results.Add(new AudioSessionInfo(
                                ProcessId: pid,
                                ProcessName: procName,
                                DisplayName: displayName,
                                PeakLevel: Math.Clamp(peak, 0f, 1f),
                                Volume: Math.Clamp(volume, 0f, 1f),
                                IsMuted: muted,
                                IsActive: state == AudioSessionState.Active,
                                IsSpotify: isSpotify));
                        }
                        catch (COMException)
                        {
                            // Session may have closed mid-scan
                        }
                        finally
                        {
                            ReleaseCom(ctrl);
                        }
                    }
                }
                catch (COMException)
                {
                    // Audio endpoint may have been disconnected
                }
                finally
                {
                    ReleaseCom(sessionEnum);
                    ReleaseCom(sessionManager);
                    ReleaseCom(device);
                }
            }
        }
        catch (COMException)
        {
            // Audio service unavailable transiently
        }
        finally
        {
            ReleaseCom(devices);
            ReleaseCom(enumerator);
        }

        // Periodically prune old PID cache entries
        if (_processNameCache.Count > 256)
        {
            long cutoff = Environment.TickCount64 - 30_000;
            foreach (var kv in _processNameCache)
            {
                if (kv.Value.Tick < cutoff)
                {
                    _processNameCache.TryRemove(kv.Key, out _);
                }
            }
        }

        return results;
    }

    public bool SetSpotifyVolume(float volume)
    {
        float clamped = Math.Clamp(volume, 0f, 1f);
        bool updatedAny = false;

        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? devices = null;

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (enumerator.EnumAudioEndpoints(EDataFlow.eRender, CoreAudioGuids.DEVICE_STATE_ACTIVE, out devices) != 0 || devices is null)
                return false;

            if (devices.GetCount(out uint deviceCount) != 0)
                return false;

            for (uint d = 0; d < deviceCount; d++)
            {
                IMMDevice? device = null;
                IAudioSessionManager2? sessionManager = null;
                IAudioSessionEnumerator? sessionEnum = null;

                try
                {
                    if (devices.Item(d, out device) != 0 || device is null)
                        continue;

                    Guid iid = CoreAudioGuids.IID_IAudioSessionManager2;
                    if (device.Activate(ref iid, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object mgrObj) != 0)
                        continue;

                    sessionManager = mgrObj as IAudioSessionManager2;
                    if (sessionManager is null)
                        continue;

                    if (sessionManager.GetSessionEnumerator(out sessionEnum) != 0 || sessionEnum is null)
                        continue;

                    if (sessionEnum.GetCount(out int count) != 0)
                        continue;

                    for (int i = 0; i < count; i++)
                    {
                        IAudioSessionControl? ctrl = null;
                        try
                        {
                            if (sessionEnum.GetSession(i, out ctrl) != 0 || ctrl is null)
                                continue;

                            if (ctrl is not IAudioSessionControl2 ctrl2)
                                continue;

                            if (ctrl2.IsSystemSoundsSession() == 0)
                                continue;

                            if (ctrl2.GetState(out AudioSessionState state) != 0 || state == AudioSessionState.Expired)
                                continue;

                            ctrl2.GetProcessId(out uint pidUint);
                            int pid = (int)pidUint;
                            if (pid <= 0)
                                continue;

                            ctrl2.GetSessionIdentifier(out string sessionId);
                            string procName = ResolveProcessName(pid, sessionId);
                            if (!AppSettings.IsSpotifyProcess(procName))
                                continue;

                            if (ctrl is ISimpleAudioVolume simpleVol)
                            {
                                Guid ctx = AppEventContext;
                                if (simpleVol.SetMasterVolume(clamped, ref ctx) == 0)
                                {
                                    updatedAny = true;
                                }
                            }
                        }
                        catch (COMException)
                        {
                        }
                        finally
                        {
                            ReleaseCom(ctrl);
                        }
                    }
                }
                catch (COMException)
                {
                }
                finally
                {
                    ReleaseCom(sessionEnum);
                    ReleaseCom(sessionManager);
                    ReleaseCom(device);
                }
            }
        }
        catch (COMException)
        {
        }
        finally
        {
            ReleaseCom(devices);
            ReleaseCom(enumerator);
        }

        return updatedAny;
    }

    public (int DeviceCount, int RawSessionCount, int ResolvedSessionCount, string? LastError) ProbeDiagnostics()
    {
        int devCount = 0;
        int rawCount = 0;
        int resolvedCount = 0;
        string? lastError = null;

        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? devices = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            int hr = enumerator.EnumAudioEndpoints(EDataFlow.eRender, CoreAudioGuids.DEVICE_STATE_ACTIVE, out devices);
            if (hr != 0 || devices is null)
                return (0, 0, 0, $"EnumAudioEndpoints HR=0x{hr:X8}");

            devices.GetCount(out uint dc);
            devCount = (int)dc;

            for (uint d = 0; d < dc; d++)
            {
                IMMDevice? device = null;
                IAudioSessionManager2? mgr = null;
                IAudioSessionEnumerator? se = null;
                try
                {
                    if (devices.Item(d, out device) != 0 || device is null) continue;
                    Guid iid = CoreAudioGuids.IID_IAudioSessionManager2;
                    int actHr = device.Activate(ref iid, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object mgrObj);
                    if (actHr != 0) { lastError = $"Activate HR=0x{actHr:X8}"; continue; }
                    mgr = mgrObj as IAudioSessionManager2;
                    if (mgr is null) continue;
                    int enumHr = mgr.GetSessionEnumerator(out se);
                    if (enumHr != 0 || se is null) { lastError = $"GetSessionEnumerator HR=0x{enumHr:X8}"; continue; }
                    se.GetCount(out int sc);
                    rawCount += sc;
                    for (int i = 0; i < sc; i++)
                    {
                        IAudioSessionControl? ctrl = null;
                        try
                        {
                            if (se.GetSession(i, out ctrl) == 0 && ctrl is IAudioSessionControl2 c2)
                            {
                                c2.GetProcessId(out uint pid);
                                if (pid > 0 && !string.IsNullOrEmpty(ResolveProcessName((int)pid)))
                                    resolvedCount++;
                            }
                        }
                        finally { ReleaseCom(ctrl); }
                    }
                }
                finally
                {
                    ReleaseCom(se);
                    ReleaseCom(mgr);
                    ReleaseCom(device);
                }
            }
        }
        catch (Exception ex)
        {
            lastError = ex.Message;
        }
        finally
        {
            ReleaseCom(devices);
            ReleaseCom(enumerator);
        }

        return (devCount, rawCount, resolvedCount, lastError);
    }

    private string ResolveProcessName(int pid, string? sessionIdentifier = null)
    {
        long now = Environment.TickCount64;
        if (_processNameCache.TryGetValue(pid, out var cached) && now - cached.Tick < 10_000)
        {
            return cached.Name;
        }

        // Tier 1: Extract .exe name directly from WASAPI session identifier (zero OpenProcess calls!)
        string name = string.IsNullOrEmpty(sessionIdentifier)
            ? string.Empty
            : ExtractExeNameFromSessionId(sessionIdentifier);

        // Tier 2: QueryFullProcessImageName with PROCESS_QUERY_LIMITED_INFORMATION (works for elevated editors)
        if (string.IsNullOrEmpty(name))
        {
            name = QueryProcessNameLimited(pid);
        }

        // Tier 3: Managed Process API fallback
        if (string.IsNullOrEmpty(name))
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                name = process.ProcessName;
            }
            catch
            {
            }
        }

        if (!string.IsNullOrEmpty(name))
        {
            _processNameCache[pid] = (name, now);
            return name;
        }

        _processNameCache.TryRemove(pid, out _);
        return string.Empty;
    }

    private static string QueryProcessNameLimited(int pid)
    {
        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (handle == IntPtr.Zero)
            return string.Empty;

        try
        {
            var buffer = new char[512];
            uint size = (uint)buffer.Length;
            if (QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0)
            {
                string fullPath = new string(buffer, 0, (int)size);
                return Path.GetFileNameWithoutExtension(fullPath);
            }
        }
        finally
        {
            CloseHandle(handle);
        }

        return string.Empty;
    }

    internal static string ExtractExeNameFromSessionId(string sessionIdentifier)
    {
        int exeIdx = sessionIdentifier.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx <= 0) return string.Empty;

        int slashIdx = sessionIdentifier.LastIndexOf('\\', exeIdx);
        if (slashIdx < 0) slashIdx = sessionIdentifier.LastIndexOf('|', exeIdx);
        int start = slashIdx + 1;
        if (start >= exeIdx) return string.Empty;

        return sessionIdentifier[start..exeIdx].Trim();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static string CleanDisplayName(string? raw, string fallbackProcessName)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith("@%SystemRoot%", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("@", StringComparison.Ordinal))
        {
            return fallbackProcessName;
        }
        return raw.Trim();
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try
            {
                Marshal.ReleaseComObject(obj);
            }
            catch
            {
            }
        }
    }
}
