namespace Freefall.Voice;

/// <summary>What the voice UI tells the user (<see cref="VoiceController.MicProblem"/>).</summary>
public static class VoiceText
{
    public const string NoAudio = "No microphone audio";
    public const string NoMicrophone = "No microphone found";
    public const string AccessOff = "Microphone access is off in Windows Settings > Privacy & security > Microphone";
    public const string InUse = "The microphone is in use by another app";
    public const string Disconnected = "The microphone was disconnected";
    public const string AudioServiceOff = "The Windows Audio service is not running";
    public const string UnsupportedFormat = "The microphone's audio format is not supported";
    public const string CouldNotHear = "I could not hear that";
    public const string SpeechNotInstalled = "On-device speech is not installed (Windows Settings > Time & language > Speech)";
}

/// <summary>A microphone could not be used; the message is for the user.</summary>
internal sealed class MicrophoneException : Exception
{
    public MicrophoneException()
    {
    }

    public MicrophoneException(string message)
        : base(message)
    {
    }

    public MicrophoneException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>Windows has no speech recognizer installed.</summary>
internal sealed class SpeechNotInstalledException : Exception
{
    public SpeechNotInstalledException()
        : base(VoiceText.SpeechNotInstalled)
    {
    }

    public SpeechNotInstalledException(string message)
        : base(message)
    {
    }

    public SpeechNotInstalledException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>Microphone failures (WASAPI HRESULTs) in plain words.</summary>
internal static class MicErrors
{
    const int EAccessDenied = unchecked((int)0x80070005);
    const int ENotFound = unchecked((int)0x80070490);
    const int AudclntDeviceInvalidated = unchecked((int)0x88890004);
    const int AudclntUnsupportedFormat = unchecked((int)0x88890008);
    const int AudclntDeviceInUse = unchecked((int)0x8889000A);
    const int AudclntServiceNotRunning = unchecked((int)0x88890010);
    const int AudclntExclusiveModeNotAllowed = unchecked((int)0x8889000E);

    public static string Describe(Exception e)
    {
        if (e is MicrophoneException m && !string.IsNullOrEmpty(m.Message))
        {
            return m.Message;
        }
        if (e is UnauthorizedAccessException)
        {
            return VoiceText.AccessOff;
        }
        if (e is NotSupportedException)
        {
            return VoiceText.UnsupportedFormat;
        }
        // The cause is often wrapped (the capture thread reports what Initialize threw).
        for (var x = e; x is not null; x = x.InnerException)
        {
            switch (x.HResult)
            {
                case EAccessDenied:
                    return VoiceText.AccessOff;
                case ENotFound:
                    return VoiceText.NoMicrophone;
                case AudclntDeviceInvalidated:
                    return VoiceText.Disconnected;
                case AudclntDeviceInUse:
                case AudclntExclusiveModeNotAllowed:
                    return VoiceText.InUse;
                case AudclntServiceNotRunning:
                    return VoiceText.AudioServiceOff;
                case AudclntUnsupportedFormat:
                    return VoiceText.UnsupportedFormat;
            }
            if (x is UnauthorizedAccessException)
            {
                return VoiceText.AccessOff;
            }
        }
        return $"The microphone could not start ({e.Message.Trim().TrimEnd('.')})";
    }

    /// <summary>Failures no handler should swallow.</summary>
    public static bool IsFatal(Exception e) =>
        e is OutOfMemoryException or StackOverflowException or AccessViolationException or ThreadAbortException;
}
