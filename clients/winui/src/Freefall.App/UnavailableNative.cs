using Freefall.Core.Interop;

namespace Freefall.App;

/// <summary>Stands in when freefall_windows_ffi.dll cannot be loaded: the windows
/// still open, and every session says why it cannot start.</summary>
internal sealed class UnavailableNative(string why) : INativeClient
{
    public string ClientName => "freefall-windows";

    public string Why { get; } = why;

    public IClientSession Open(SessionOptions options, Action<string> onJson, Action<byte[]> onVoice) =>
        throw new SessionRefusedException(Why);

    public BrainPlace PlaceBrain(string url) => new(false, url, null, Why);

    public RecipientList Recipients(string sessionCreatedJson, string brainUrl, IReadOnlyDictionary<string, string> baseUrls) =>
        new([], "", Why);

    public IReadOnlyList<AppWindowInfo> ListApps() => [];

    public PasswordFields PasswordRects(int x, int y, int waitMs) => new([], Why);
}
