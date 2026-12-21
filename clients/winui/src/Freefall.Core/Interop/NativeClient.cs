using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Freefall.Core.Interop;

/// <summary>
/// freefall_windows_ffi.dll (clients/windows-ffi): the Rust session, safety
/// rules and Windows backends. The DLL sits next to the app.
/// </summary>
public sealed partial class NativeClient : INativeClient
{
    const string Dll = "freefall_windows_ffi";

    /// <summary>The ABI this app was written against (clients/windows-ffi ABI_VERSION).</summary>
    public const uint AbiVersion = 1;

    [LibraryImport(Dll)]
    private static partial uint ff_abi_version();

    [LibraryImport(Dll)]
    private static partial void ff_string_free(nint s);

    [LibraryImport(Dll)]
    private static partial nint ff_client_name();

    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial nint ff_session_open(
        string config,
        delegate* unmanaged[Cdecl]<nint, int, byte*, nuint, void> callback,
        nint user,
        out nint error);

    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int ff_session_send(nint session, string command);

    [LibraryImport(Dll)]
    private static unsafe partial int ff_session_audio(nint session, byte* pcm, nuint len);

    [LibraryImport(Dll)]
    private static partial void ff_session_close(nint session);

    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint ff_brain_place(string url);

    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint ff_recipients(string created, string brain, string baseUrls);

    [LibraryImport(Dll)]
    private static partial nint ff_list_apps();

    [LibraryImport(Dll)]
    private static partial nint ff_password_rects(int x, int y, uint waitMs);

    const int EventJson = 1;
    const int EventVoice = 2;

    /// <summary>Loads the DLL and checks its ABI. Throws when it is missing or does not match.</summary>
    public NativeClient()
    {
        var abi = ff_abi_version();
        if (abi != AbiVersion)
        {
            throw new InvalidOperationException(
                $"freefall_windows_ffi.dll speaks ABI {abi}; this app needs {AbiVersion}. Reinstall Freefall.");
        }
        ClientName = Take(ff_client_name()) ?? "freefall-windows";
    }

    public string ClientName { get; }

    static string? Take(nint s)
    {
        if (s == 0)
        {
            return null;
        }
        try
        {
            return Marshal.PtrToStringUTF8(s);
        }
        finally
        {
            ff_string_free(s);
        }
    }

    public IClientSession Open(SessionOptions options, Action<string> onJson, Action<byte[]> onVoice)
    {
        var session = new Session(onJson, onVoice);
        nint handle;
        nint error;
        unsafe
        {
            handle = ff_session_open(options.ToJson(), &OnEvent, GCHandle.ToIntPtr(session.Self), out error);
        }
        if (handle == 0)
        {
            session.Self.Free();
            throw new SessionRefusedException(Take(error) ?? "the session could not start");
        }
        session.Handle = handle;
        return session;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static unsafe void OnEvent(nint user, int kind, byte* data, nuint len)
    {
        // Nothing may escape into Rust: a throwing handler is the app's bug, not the session's.
        try
        {
            if (GCHandle.FromIntPtr(user).Target is not Session s)
            {
                return;
            }
            s.CallbackThread = Environment.CurrentManagedThreadId;
            var span = new ReadOnlySpan<byte>(data, checked((int)len));
            if (kind == EventJson)
            {
                s.OnJson(Encoding.UTF8.GetString(span));
            }
            else if (kind == EventVoice)
            {
                s.OnVoice(span.ToArray());
            }
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine($"freefall: event handler failed: {e}");
        }
    }

    sealed class Session : IClientSession
    {
        public readonly GCHandle Self;
        public readonly Action<string> OnJson;
        public readonly Action<byte[]> OnVoice;
        public nint Handle;
        public volatile int CallbackThread = -1;
        int _closed;

        public Session(Action<string> onJson, Action<byte[]> onVoice)
        {
            OnJson = onJson;
            OnVoice = onVoice;
            Self = GCHandle.Alloc(this);
        }

        public bool Send(string commandJson) => Volatile.Read(ref _closed) == 0 && ff_session_send(Handle, commandJson) == 0;

        public unsafe bool SendAudio(ReadOnlySpan<byte> pcm)
        {
            if (Volatile.Read(ref _closed) != 0 || pcm.IsEmpty)
            {
                return false;
            }
            fixed (byte* p = pcm)
            {
                return ff_session_audio(Handle, p, (nuint)pcm.Length) == 0;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }
            // Closing joins the session thread: never from that thread itself.
            if (Environment.CurrentManagedThreadId == CallbackThread)
            {
                ThreadPool.QueueUserWorkItem(_ => Close());
            }
            else
            {
                Close();
            }
        }

        void Close()
        {
            ff_session_close(Handle);
            Self.Free();
        }
    }

    public BrainPlace PlaceBrain(string url)
    {
        var text = Take(ff_brain_place(url)) ?? """{"error":"no answer"}""";
        using var doc = JsonDocument.Parse(text);
        var r = doc.RootElement;
        if (r.TryGetProperty("error", out var e))
        {
            return new BrainPlace(false, url, null, e.GetString());
        }
        return new BrainPlace(
            r.GetProperty("start").GetBoolean(),
            r.GetProperty("url").GetString() ?? url,
            r.TryGetProperty("moved", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null,
            null);
    }

    public RecipientList Recipients(string sessionCreatedJson, string brainUrl, IReadOnlyDictionary<string, string> baseUrls)
    {
        var urls = JsonSerializer.Serialize(baseUrls, FfiJson.Default.IReadOnlyDictionaryStringString);
        var text = Take(ff_recipients(sessionCreatedJson, brainUrl, urls)) ?? """{"error":"no answer"}""";
        using var doc = JsonDocument.Parse(text);
        var r = doc.RootElement;
        if (r.TryGetProperty("error", out var e))
        {
            return new RecipientList([], "", e.GetString());
        }
        var names = r.GetProperty("recipients").EnumerateArray().Select(x => x.GetString() ?? "").ToList();
        return new RecipientList(names, r.GetProperty("line").GetString() ?? "", null);
    }

    public IReadOnlyList<AppWindowInfo> ListApps()
    {
        var text = Take(ff_list_apps()) ?? "[]";
        using var doc = JsonDocument.Parse(text);
        return
        [
            .. doc.RootElement.EnumerateArray().Select(a => new AppWindowInfo(
                a.GetProperty("name").GetString() ?? "",
                a.GetProperty("pid").GetUInt32(),
                a.GetProperty("title").GetString() ?? "")),
        ];
    }

    public PasswordFields PasswordRects(int x, int y, int waitMs)
    {
        var text = Take(ff_password_rects(x, y, (uint)Math.Clamp(waitMs, 50, 5000))) ?? """{"error":"no answer"}""";
        using var doc = JsonDocument.Parse(text);
        var r = doc.RootElement;
        if (r.TryGetProperty("error", out var e))
        {
            return new PasswordFields([], e.GetString() ?? "unknown");
        }
        return new PasswordFields(
            [.. r.GetProperty("rects").EnumerateArray().Select(a => a.EnumerateArray().Select(v => v.GetInt32()).ToArray())],
            null);
    }
}
