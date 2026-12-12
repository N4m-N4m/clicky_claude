namespace Clicky.Companion;

/// <summary>
/// Which speech engines Clicky uses. "auto" picks the cloud service when its
/// key is saved (AssemblyAI / ElevenLabs) and the free local one otherwise
/// (Whisper on this PC / Windows voices).
/// </summary>
public static class SpeechServices
{
    /// <summary>
    /// Why the cloud voice isn't the one speaking, when it failed this run ("this voice needs a paid
    /// plan…"); null when it works or wasn't tried. Set by the app, shown on Settings → Voice,
    /// cleared when settings are saved (a new voice is tried again).
    /// </summary>
    public static string? CloudVoiceProblem { get; set; }

    public const string Auto = "auto";
    public const string Off = "off";

    public const string AssemblyAi = "assemblyai";
    public const string LocalWhisper = "local";

    public const string ElevenLabs = "elevenlabs";
    public const string WindowsVoice = "windows";

    public static IReadOnlyList<ProviderChoice> InputChoices { get; } = new[]
    {
        new ProviderChoice(Auto, "Automatic (AssemblyAI if its key is saved, else this PC)"),
        new ProviderChoice(LocalWhisper, "This PC (Whisper, free, offline)"),
        new ProviderChoice(AssemblyAi, "AssemblyAI (key required)"),
        new ProviderChoice(Off, "Off (type with Ctrl+Alt+Space)"),
    };

    public static IReadOnlyList<ProviderChoice> OutputChoices { get; } = new[]
    {
        new ProviderChoice(Auto, "Automatic (ElevenLabs if its key is saved, else Windows)"),
        new ProviderChoice(WindowsVoice, "Windows voice (free, offline)"),
        new ProviderChoice(ElevenLabs, "ElevenLabs (key required)"),
        new ProviderChoice(Off, "Off (text replies only)"),
    };

    /// <summary>The input engine to use: assemblyai, local or off.</summary>
    public static string ResolveInput(string? setting, bool hasAssemblyAiKey) => setting switch
    {
        Off => Off,
        LocalWhisper => LocalWhisper,
        AssemblyAi => hasAssemblyAiKey ? AssemblyAi : LocalWhisper,
        _ => hasAssemblyAiKey ? AssemblyAi : LocalWhisper,
    };

    /// <summary>The output engine to use: elevenlabs, windows or off.</summary>
    public static string ResolveOutput(string? setting, bool hasElevenLabsKey) => setting switch
    {
        Off => Off,
        WindowsVoice => WindowsVoice,
        ElevenLabs => hasElevenLabsKey ? ElevenLabs : WindowsVoice,
        _ => hasElevenLabsKey ? ElevenLabs : WindowsVoice,
    };
}
