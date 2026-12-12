using System.Diagnostics;
using System.Runtime.InteropServices;
using SpotifyDucker.Models;

namespace SpotifyDucker.Audio;

public interface ISpotifyMediaController
{
    SpotifyTrackInfo GetTrackInfo();
    bool TryPause();
    bool TryPlay();
}

/// <summary>
/// Controls ONLY Spotify via Windows 10/11 Global System Media Transport Controls (GSMTC)
/// using pure WinRT COM ABI (zero external NuGet dependencies), with targeted WM_APPCOMMAND fallback.
/// </summary>
public sealed unsafe class WindowsSpotifyMediaController : ISpotifyMediaController
{
    private const string ManagerClassName = "Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager";

    private static readonly Guid IID_IGsmtcSessionManagerStatics = new("2050c4ee-11a0-57de-aed7-c97c70338245");
    private static readonly Guid IID_IAsyncInfo = new("00000036-0000-0000-C000-000000000046");

    private const int PlaybackStatus_Playing = 4;
    private const int AsyncStatus_Started = 0;
    private const int AsyncStatus_Completed = 1;

    // WM_APPCOMMAND fallback constants
    private const uint WM_APPCOMMAND = 0x0319;
    private const int APPCOMMAND_MEDIA_PLAY = 46;
    private const int APPCOMMAND_MEDIA_PAUSE = 47;

    private readonly object _sync = new();
    private IntPtr _sessionManager = IntPtr.Zero;
    private long _lastManagerAttemptTick;

    public SpotifyTrackInfo GetTrackInfo()
    {
        lock (_sync)
        {
            IntPtr session = FindSpotifySession();
            if (session == IntPtr.Zero)
                return GetWindowTitleFallbackTrackInfo();

            try
            {
                bool isPlaying = GetSessionIsPlaying(session);
                var (title, artist) = GetSessionMediaProperties(session);
                return new SpotifyTrackInfo(true, isPlaying, title, artist);
            }
            catch
            {
                return GetWindowTitleFallbackTrackInfo();
            }
            finally
            {
                ReleaseIUnknown(session);
            }
        }
    }

    public bool TryPause()
    {
        lock (_sync)
        {
            IntPtr session = FindSpotifySession();
            if (session != IntPtr.Zero)
            {
                try
                {
                    if (InvokeSessionBoolAsync(session, vtableIndex: 11)) // TryPauseAsync
                        return true;
                }
                catch
                {
                }
                finally
                {
                    ReleaseIUnknown(session);
                }
            }
        }

        // Fallback: send targeted APPCOMMAND_MEDIA_PAUSE only to Spotify's window
        return SendAppCommandToSpotify(APPCOMMAND_MEDIA_PAUSE);
    }

    public bool TryPlay()
    {
        lock (_sync)
        {
            IntPtr session = FindSpotifySession();
            if (session != IntPtr.Zero)
            {
                try
                {
                    if (InvokeSessionBoolAsync(session, vtableIndex: 10)) // TryPlayAsync
                        return true;
                }
                catch
                {
                }
                finally
                {
                    ReleaseIUnknown(session);
                }
            }
        }

        // Fallback: send targeted APPCOMMAND_MEDIA_PLAY only to Spotify's window
        return SendAppCommandToSpotify(APPCOMMAND_MEDIA_PLAY);
    }

    private IntPtr EnsureSessionManager()
    {
        if (_sessionManager != IntPtr.Zero)
            return _sessionManager;

        long now = Environment.TickCount64;
        if (now - _lastManagerAttemptTick < 2000)
            return IntPtr.Zero;
        _lastManagerAttemptTick = now;

        IntPtr hClass = IntPtr.Zero;
        IntPtr statics = IntPtr.Zero;
        IntPtr asyncOp = IntPtr.Zero;

        try
        {
            if (WindowsCreateString(ManagerClassName, (uint)ManagerClassName.Length, out hClass) != 0)
                return IntPtr.Zero;

            Guid iid = IID_IGsmtcSessionManagerStatics;
            if (RoGetActivationFactory(hClass, ref iid, out statics) != 0 || statics == IntPtr.Zero)
                return IntPtr.Zero;

            // IGlobalSystemMediaTransportControlsSessionManagerStatics::RequestAsync -> slot 6
            var vtable = *(void***)statics;
            var requestAsync = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)vtable[6];
            if (requestAsync(statics, out asyncOp) != 0 || asyncOp == IntPtr.Zero)
                return IntPtr.Zero;

            if (!WaitForAsyncCompletion(asyncOp, timeoutMs: 800))
                return IntPtr.Zero;

            // IAsyncOperation<SessionManager>::GetResults -> slot 8
            var opVtable = *(void***)asyncOp;
            var getResults = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)opVtable[8];
            if (getResults(asyncOp, out IntPtr mgr) == 0 && mgr != IntPtr.Zero)
            {
                _sessionManager = mgr;
                return _sessionManager;
            }
        }
        catch
        {
            // GSMTC unavailable on this system/session
        }
        finally
        {
            ReleaseIUnknown(asyncOp);
            ReleaseIUnknown(statics);
            if (hClass != IntPtr.Zero)
                WindowsDeleteString(hClass);
        }

        return IntPtr.Zero;
    }

    private IntPtr FindSpotifySession()
    {
        IntPtr mgr = EnsureSessionManager();
        if (mgr == IntPtr.Zero)
            return IntPtr.Zero;

        IntPtr vectorView = IntPtr.Zero;
        try
        {
            // IGlobalSystemMediaTransportControlsSessionManager::GetSessions -> slot 7
            var mgrVtable = *(void***)mgr;
            var getSessions = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)mgrVtable[7];
            if (getSessions(mgr, out vectorView) != 0 || vectorView == IntPtr.Zero)
                return IntPtr.Zero;

            // IVectorView::get_Size -> slot 7
            var vecVtable = *(void***)vectorView;
            var getSize = (delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)vecVtable[7];
            if (getSize(vectorView, out uint count) != 0 || count == 0)
                return IntPtr.Zero;

            // IVectorView::GetAt -> slot 6
            var getAt = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)vecVtable[6];

            for (uint i = 0; i < count; i++)
            {
                if (getAt(vectorView, i, out IntPtr session) != 0 || session == IntPtr.Zero)
                    continue;

                string appId = GetSessionAppId(session);
                if (appId.Contains("Spotify", StringComparison.OrdinalIgnoreCase))
                {
                    return session; // Caller owns and releases this pointer
                }

                ReleaseIUnknown(session);
            }
        }
        catch
        {
            // Reset manager if COM proxy invalidated
            ReleaseIUnknown(_sessionManager);
            _sessionManager = IntPtr.Zero;
        }
        finally
        {
            ReleaseIUnknown(vectorView);
        }

        return IntPtr.Zero;
    }

    private static string GetSessionAppId(IntPtr session)
    {
        // IGlobalSystemMediaTransportControlsSession::get_SourceAppUserModelId -> slot 6
        var vtable = *(void***)session;
        var getAppId = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)vtable[6];
        if (getAppId(session, out IntPtr hstr) != 0 || hstr == IntPtr.Zero)
            return string.Empty;

        try
        {
            return HStringToManaged(hstr);
        }
        finally
        {
            WindowsDeleteString(hstr);
        }
    }

    private static bool GetSessionIsPlaying(IntPtr session)
    {
        // IGlobalSystemMediaTransportControlsSession::GetPlaybackInfo -> slot 9
        var vtable = *(void***)session;
        var getPlaybackInfo = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)vtable[9];
        if (getPlaybackInfo(session, out IntPtr playbackInfo) != 0 || playbackInfo == IntPtr.Zero)
            return false;

        try
        {
            // IGlobalSystemMediaTransportControlsSessionPlaybackInfo::get_PlaybackStatus -> slot 7
            var infoVtable = *(void***)playbackInfo;
            var getStatus = (delegate* unmanaged[Stdcall]<IntPtr, out int, int>)infoVtable[7];
            if (getStatus(playbackInfo, out int status) != 0)
                return false;

            return status == PlaybackStatus_Playing;
        }
        finally
        {
            ReleaseIUnknown(playbackInfo);
        }
    }

    private static (string Title, string Artist) GetSessionMediaProperties(IntPtr session)
    {
        // IGlobalSystemMediaTransportControlsSession::TryGetMediaPropertiesAsync -> slot 7
        var vtable = *(void***)session;
        var tryGetProps = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)vtable[7];
        if (tryGetProps(session, out IntPtr asyncOp) != 0 || asyncOp == IntPtr.Zero)
            return (string.Empty, string.Empty);

        IntPtr props = IntPtr.Zero;
        try
        {
            if (!WaitForAsyncCompletion(asyncOp, timeoutMs: 250))
                return (string.Empty, string.Empty);

            var opVtable = *(void***)asyncOp;
            var getResults = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)opVtable[8];
            if (getResults(asyncOp, out props) != 0 || props == IntPtr.Zero)
                return (string.Empty, string.Empty);

            var propsVtable = *(void***)props;
            var getTitle = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)propsVtable[6];
            var getArtist = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)propsVtable[9];

            string title = string.Empty;
            string artist = string.Empty;

            if (getTitle(props, out IntPtr hTitle) == 0 && hTitle != IntPtr.Zero)
            {
                try { title = HStringToManaged(hTitle); }
                finally { WindowsDeleteString(hTitle); }
            }

            if (getArtist(props, out IntPtr hArtist) == 0 && hArtist != IntPtr.Zero)
            {
                try { artist = HStringToManaged(hArtist); }
                finally { WindowsDeleteString(hArtist); }
            }

            return (title, artist);
        }
        finally
        {
            ReleaseIUnknown(props);
            ReleaseIUnknown(asyncOp);
        }
    }

    private static bool InvokeSessionBoolAsync(IntPtr session, int vtableIndex)
    {
        var vtable = *(void***)session;
        var invoke = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)vtable[vtableIndex];
        if (invoke(session, out IntPtr asyncOp) != 0 || asyncOp == IntPtr.Zero)
            return false;

        try
        {
            if (!WaitForAsyncCompletion(asyncOp, timeoutMs: 600))
                return false;

            var opVtable = *(void***)asyncOp;
            var getResults = (delegate* unmanaged[Stdcall]<IntPtr, out byte, int>)opVtable[8];
            if (getResults(asyncOp, out byte succeeded) != 0)
                return false;

            return succeeded != 0;
        }
        finally
        {
            ReleaseIUnknown(asyncOp);
        }
    }

    private static bool WaitForAsyncCompletion(IntPtr asyncOp, int timeoutMs)
    {
        Guid iidAsyncInfo = IID_IAsyncInfo;
        var vtable = *(void***)asyncOp;
        var qi = (delegate* unmanaged[Stdcall]<IntPtr, ref Guid, out IntPtr, int>)vtable[0];
        if (qi(asyncOp, ref iidAsyncInfo, out IntPtr asyncInfo) != 0 || asyncInfo == IntPtr.Zero)
            return false;

        try
        {
            var infoVtable = *(void***)asyncInfo;
            var getStatus = (delegate* unmanaged[Stdcall]<IntPtr, out int, int>)infoVtable[7];

            long deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                if (getStatus(asyncInfo, out int status) != 0)
                    return false;

                if (status == AsyncStatus_Completed)
                    return true;

                if (status != AsyncStatus_Started)
                    return false;

                Thread.Sleep(5);
            }

            return false;
        }
        finally
        {
            ReleaseIUnknown(asyncInfo);
        }
    }

    private static SpotifyTrackInfo GetWindowTitleFallbackTrackInfo()
    {
        try
        {
            foreach (var proc in Process.GetProcessesByName("Spotify"))
            {
                using (proc)
                {
                    if (proc.MainWindowHandle == IntPtr.Zero) continue;
                    string title = proc.MainWindowTitle;
                    if (string.IsNullOrWhiteSpace(title)) continue;

                    bool isIdleTitle =
                        title.Equals("Spotify", StringComparison.OrdinalIgnoreCase) ||
                        title.Equals("Spotify Free", StringComparison.OrdinalIgnoreCase) ||
                        title.Equals("Spotify Premium", StringComparison.OrdinalIgnoreCase);

                    if (isIdleTitle)
                        return new SpotifyTrackInfo(true, false, string.Empty, string.Empty);

                    int sep = title.IndexOf(" - ", StringComparison.Ordinal);
                    if (sep > 0)
                    {
                        return new SpotifyTrackInfo(true, true, title[(sep + 3)..].Trim(), title[..sep].Trim());
                    }

                    return new SpotifyTrackInfo(true, true, title, string.Empty);
                }
            }
        }
        catch
        {
        }

        return SpotifyTrackInfo.Unavailable;
    }

    private static bool SendAppCommandToSpotify(int appCommand)
    {
        try
        {
            bool sent = false;
            foreach (var proc in Process.GetProcessesByName("Spotify"))
            {
                using (proc)
                {
                    if (proc.MainWindowHandle != IntPtr.Zero)
                    {
                        PostMessage(proc.MainWindowHandle, WM_APPCOMMAND, IntPtr.Zero, (IntPtr)(appCommand << 16));
                        sent = true;
                    }
                }
            }
            return sent;
        }
        catch
        {
            return false;
        }
    }

    private static string HStringToManaged(IntPtr hstring)
    {
        IntPtr buffer = WindowsGetStringRawBuffer(hstring, out uint length);
        if (buffer == IntPtr.Zero || length == 0)
            return string.Empty;
        return Marshal.PtrToStringUni(buffer, (int)length) ?? string.Empty;
    }

    private static void ReleaseIUnknown(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return;
        var vtable = *(void***)ptr;
        var release = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtable[2];
        release(ptr);
    }

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
