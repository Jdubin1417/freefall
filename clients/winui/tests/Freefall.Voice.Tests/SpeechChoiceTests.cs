using System.Globalization;
using NAudio.CoreAudioApi;
using Freefall.Voice;

namespace Freefall.Voice.Tests;

public sealed class SpeechChoiceTests
{
    [Theory]
    [InlineData(0.0, -4)]
    [InlineData(0.25, -2)]
    [InlineData(0.5, 0)]
    [InlineData(0.75, 2)]
    [InlineData(1.0, 4)]
    [InlineData(-3.0, -4)]
    [InlineData(7.0, 4)]
    [InlineData(double.NaN, 0)]
    public void Speed_maps_onto_the_SAPI_rate(double speed, int rate) => Assert.Equal(rate, SpeechRate.ToSapi(speed));

    static readonly CultureInfo[] Installed = [new("en-US"), new("de-DE"), new("en-GB"), new("fr-FR")];

    [Theory]
    [InlineData("de-DE", "en-US", 1)]
    [InlineData("en-gb", "en-US", 2)]
    [InlineData("en_GB", "en-US", 2)]
    [InlineData("fr", "en-US", 3)]
    [InlineData("de-AT", "en-US", 1)]
    [InlineData("", "fr-FR", 3)]
    [InlineData("ja-JP", "en-GB", 2)]
    [InlineData("", "ja-JP", 0)]
    [InlineData("  ", "es-ES", 0)]
    public void Recognizer_follows_the_voice_language_then_the_UI(string language, string ui, int expected) =>
        Assert.Equal(expected, RecognizerChoice.Pick(Installed, language, new CultureInfo(ui)));

    [Fact]
    public void No_recognizer_installed_is_minus_one() =>
        Assert.Equal(-1, RecognizerChoice.Pick([], "en-US", CultureInfo.InvariantCulture));

    [Theory]
    [InlineData(unchecked((int)0x80070005), VoiceText.AccessOff)]
    [InlineData(unchecked((int)0x80070490), VoiceText.NoMicrophone)]
    [InlineData(unchecked((int)0x88890004), VoiceText.Disconnected)]
    [InlineData(unchecked((int)0x8889000A), VoiceText.InUse)]
    [InlineData(unchecked((int)0x88890010), VoiceText.AudioServiceOff)]
    [InlineData(unchecked((int)0x88890008), VoiceText.UnsupportedFormat)]
    public void Device_errors_read_in_plain_words(int hresult, string text)
    {
        Assert.Equal(text, MicErrors.Describe(new CoreAudioException("x", hresult)));
        Assert.Equal(text, MicErrors.Describe(new InvalidOperationException("wrapped", new CoreAudioException("x", hresult))));
    }

    [Fact]
    public void Other_errors_keep_their_own_words()
    {
        Assert.Equal(VoiceText.AccessOff, MicErrors.Describe(new UnauthorizedAccessException()));
        Assert.Equal(VoiceText.NoMicrophone, MicErrors.Describe(new MicrophoneException(VoiceText.NoMicrophone)));
        Assert.Equal("The microphone could not start (it broke)", MicErrors.Describe(new InvalidOperationException("it broke.")));
    }
}
