using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Clicky.Companion;

/// <summary>
/// Reads/writes non-secret user settings to %APPDATA%\Clicky\settings.json.
/// </summary>
public class SettingsStore
{
    private readonly string _filePath;
    private readonly object _lock = new();
    private SettingsData _data;

    public SettingsStore()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Clicky", "settings.json"))
    {
    }

    internal SettingsStore(string filePath)
    {
        _filePath = filePath;
        _data = Load();
    }

    public string LlmProvider
    {
        get { lock (_lock) return _data.LlmProvider; }
        set { lock (_lock) { _data.LlmProvider = value; Save(); } }
    }

    public string LlmModel
    {
        get { lock (_lock) return _data.LlmModel; }
        set { lock (_lock) { _data.LlmModel = value; Save(); } }
    }

    /// <summary>ElevenLabs' "Adam" voice, used until the user picks another.</summary>
    public const string DefaultElevenLabsVoiceId = "pNInz6obpgDQGcFmaJgB";

    public string ElevenLabsVoiceId
    {
        get { lock (_lock) return _data.ElevenLabsVoiceId; }
        set { lock (_lock) { _data.ElevenLabsVoiceId = value; Save(); } }
    }

    public bool OnboardingComplete
    {
        get { lock (_lock) return _data.OnboardingComplete; }
        set { lock (_lock) { _data.OnboardingComplete = value; Save(); } }
    }

    public bool AnalyticsOptOut
    {
        get { lock (_lock) return _data.AnalyticsOptOut; }
        set { lock (_lock) { _data.AnalyticsOptOut = value; Save(); } }
    }

    /// <summary>
    /// Hides Clicky's idle cursor-following overlay while still allowing
    /// explicit AI pointing/drawing after a voice turn.
    /// </summary>
    /// <summary>Speech-to-text engine: auto, local, assemblyai or off (see <see cref="SpeechServices"/>).</summary>
    public string SpeechInput
    {
        get { lock (_lock) return _data.SpeechInput; }
        set { lock (_lock) { _data.SpeechInput = value; Save(); } }
    }

    /// <summary>Text-to-speech engine: auto, windows, elevenlabs or off.</summary>
    public string SpeechOutput
    {
        get { lock (_lock) return _data.SpeechOutput; }
        set { lock (_lock) { _data.SpeechOutput = value; Save(); } }
    }

    /// <summary>The right Windows key opens the typed prompt instead of Start/search.</summary>
    public bool RightWinOpensPrompt
    {
        get { lock (_lock) return _data.RightWinOpensPrompt; }
        set { lock (_lock) { _data.RightWinOpensPrompt = value; Save(); } }
    }

    /// <summary>Claude Code model alias for agent tasks ("opus", "sonnet", "haiku").</summary>
    public string AgentModel
    {
        get { lock (_lock) return _data.AgentModel; }
        set { lock (_lock) { _data.AgentModel = value; Save(); } }
    }

    /// <summary>The chord held to talk: a <see cref="Clicky.Hotkey.PushToTalkShortcut"/> name.</summary>
    public Clicky.Hotkey.PushToTalkShortcut PushToTalkChord
    {
        get { lock (_lock) return Clicky.Hotkey.PushToTalkShortcutExtensions.Parse(_data.PushToTalkChord); }
        set { lock (_lock) { _data.PushToTalkChord = value.ToString(); Save(); } }
    }

    /// <summary>
    /// When a task could use one of the user's Claude skills, Clicky names them in the plan
    /// and asks first. Off: tasks use matching skills without asking.
    /// </summary>
    public bool AskBeforeUsingSkills
    {
        get { lock (_lock) return _data.AskBeforeUsingSkills; }
        set { lock (_lock) { _data.AskBeforeUsingSkills = value; Save(); } }
    }

    /// <summary>Skills (folder names) the user turned off: tasks never get them.</summary>
    public IReadOnlyList<string> DisabledSkills
    {
        get { lock (_lock) return _data.DisabledSkills.ToList(); }
        set { lock (_lock) { _data.DisabledSkills = value.Distinct(StringComparer.OrdinalIgnoreCase).ToList(); Save(); } }
    }

    /// <summary>
    /// Git repository (a GitHub URL) that app knowledge is shared through; empty = not shared.
    /// Only notes about the software go there (see <see cref="SharedKnowledge"/>).
    /// </summary>
    public string KnowledgeShareRepo
    {
        get { lock (_lock) return _data.KnowledgeShareRepo; }
        set { lock (_lock) { _data.KnowledgeShareRepo = (value ?? "").Trim(); Save(); } }
    }

    /// <summary>
    /// Dev mode: when Clicky runs from a git checkout, pull its upstream branch now and then
    /// and rebuild + restart itself when there is something new (DevUpdateService). On by default.
    /// </summary>
    public bool DevAutoUpdate
    {
        get { lock (_lock) return _data.DevAutoUpdate; }
        set { lock (_lock) { _data.DevAutoUpdate = value; Save(); } }
    }

    public bool GamerModeEnabled
    {
        get { lock (_lock) return _data.GamerModeEnabled; }
        set { lock (_lock) { _data.GamerModeEnabled = value; Save(); } }
    }

    /// <summary>
    /// NAudio MMDevice ID of the user-selected input (microphone) device.
    /// Empty string means "use whatever Windows currently considers the default".
    /// </summary>
    public string MicrophoneDeviceId
    {
        get { lock (_lock) return _data.MicrophoneDeviceId; }
        set { lock (_lock) { _data.MicrophoneDeviceId = value ?? ""; Save(); } }
    }

    /// <summary>
    /// NAudio MMDevice ID of the user-selected output (speaker/headphone) device.
    /// Empty string means "use whatever Windows currently considers the default".
    /// </summary>
    public string SpeakerDeviceId
    {
        get { lock (_lock) return _data.SpeakerDeviceId; }
        set { lock (_lock) { _data.SpeakerDeviceId = value ?? ""; Save(); } }
    }

    private SettingsData Load()
    {
        try
        {
            if (!File.Exists(_filePath))
                return new SettingsData();

            var json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<SettingsData>(json) ?? new SettingsData();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SettingsStore: failed to load settings: {ex.Message}");
            return new SettingsData();
        }
    }

    private void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath)!;
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var options = new JsonSerializerOptions { WriteIndented = true };
            var json = JsonSerializer.Serialize(_data, options);
            File.WriteAllText(_filePath, json);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SettingsStore: failed to save settings: {ex.Message}");
        }
    }

    internal class SettingsData
    {
        [JsonPropertyName("llmProvider")]
        public string LlmProvider { get; set; } = LlmProviderCatalog.DefaultProvider;

        [JsonPropertyName("llmModel")]
        public string LlmModel { get; set; } = "sonnet";

        [JsonPropertyName("agentModel")]
        public string AgentModel { get; set; } = "opus";

        [JsonPropertyName("rightWinOpensPrompt")]
        public bool RightWinOpensPrompt { get; set; } = true;

        [JsonPropertyName("speechInput")]
        public string SpeechInput { get; set; } = SpeechServices.Auto;

        [JsonPropertyName("speechOutput")]
        public string SpeechOutput { get; set; } = SpeechServices.Auto;

        [JsonPropertyName("elevenLabsVoiceId")]
        // Default to Adam — one of ElevenLabs' built-in default voices that free
        // API tier users are allowed to synthesize. Library voices (like the
        // previous default) require a paid plan and 402 at runtime.
        public string ElevenLabsVoiceId { get; set; } = DefaultElevenLabsVoiceId;

        [JsonPropertyName("onboardingComplete")]
        public bool OnboardingComplete { get; set; }

        [JsonPropertyName("analyticsOptOut")]
        public bool AnalyticsOptOut { get; set; }

        [JsonPropertyName("devAutoUpdate")]
        public bool DevAutoUpdate { get; set; } = true;

        [JsonPropertyName("gamerModeEnabled")]
        public bool GamerModeEnabled { get; set; }

        [JsonPropertyName("microphoneDeviceId")]
        public string MicrophoneDeviceId { get; set; } = "";

        [JsonPropertyName("speakerDeviceId")]
        public string SpeakerDeviceId { get; set; } = "";

        [JsonPropertyName("pushToTalkChord")]
        public string PushToTalkChord { get; set; } = "";

        [JsonPropertyName("askBeforeUsingSkills")]
        public bool AskBeforeUsingSkills { get; set; } = true;

        [JsonPropertyName("disabledSkills")]
        public List<string> DisabledSkills { get; set; } = new();

        [JsonPropertyName("knowledgeShareRepo")]
        public string KnowledgeShareRepo { get; set; } = "";
    }
}
