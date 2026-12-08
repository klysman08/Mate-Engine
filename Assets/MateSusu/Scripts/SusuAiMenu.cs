using UnityEngine;

/// <summary>
/// The AI settings window, opened from the settings button at the top of the chat window. It holds the options
/// kept in <see cref="SusuAiSettings"/>: API keys, the user's profile (name, Japanese level, a few words about
/// them), the chat model (Gemini, newest models read from Google), Susu's voice (ElevenLabs), the language she
/// replies in, the microphone language, and voice/body toggles. The MyAnimeList options have their own window
/// (<see cref="SusuAnimeMenu"/>). NEW CHAT starts a fresh conversation and switches to the chat window.
/// </summary>
public class SusuAiMenu : SusuSettingsWindow
{
    public static SusuAiMenu Instance { get; private set; }

    protected override string WindowName => "AiMenuCanvas";
    protected override string Title => "AI SETTINGS";
    protected override string LogTag => "SusuAI";
    protected override (string label, System.Action onClick) FooterLeft => ("NEW CHAT", NewChatAndOpen);

    void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(this); return; }
        Instance = this;
    }

    protected override void OnEnable()
    {
        base.OnEnable();
        SusuGeminiModels.Changed += Refresh;
    }

    protected override void OnDisable()
    {
        base.OnDisable();
        SusuGeminiModels.Changed -= Refresh;
    }

    protected override void BuildRows()
    {
        Section("GEMINI KEY (CHAT, FREE)");
        KeyField("Gemini Key", () => SusuAiSettings.GeminiKeySource, () => SusuAiSettings.GeminiKey, v => SusuAiSettings.GeminiKey = v);

        Section("ELEVENLABS KEY (VOICE AND MIC)");
        KeyField("ElevenLabs Key", () => SusuAiSettings.ElevenLabsKeySource, () => SusuAiSettings.ElevenLabsKey, v => SusuAiSettings.ElevenLabsKey = v);

        Section("MY NAME");
        TextField("User Name", "What should Susu call you?", false, RowHeight, SusuAiSettings.UserNameLimit,
            () => SusuAiSettings.UserName, v => SusuAiSettings.UserName = v);

        Section("MY JAPANESE LEVEL");
        Choice(new[] { "STARTING", "N5", "N4", "N3+" }, new[] { "beginner", "n5", "n4", "n3" },
            () => SusuAiSettings.UserLevel, v => SusuAiSettings.UserLevel = v);

        Section("ABOUT ME");
        TextField("User About", "Hobbies, work, why you study Japanese...", true, 140f, SusuAiSettings.UserAboutLimit,
            () => SusuAiSettings.UserAbout, v => SusuAiSettings.UserAbout = v);

        Section("CHAT MODEL (GEMINI)");
        Picker("Chat Model", () => SusuAiSettings.ChatModels, () => SusuAiSettings.ChatModel, v => SusuAiSettings.ChatModel = v);
        Note(() => SusuGeminiModels.Status.Length > 0 ? SusuGeminiModels.Status
            : SusuAiSettings.GeminiKey.Length > 0 ? "Newest Gemini models from your key, best first."
            : "Add the Gemini key to see the newest models.");

        Section("SUSU'S VOICE (ELEVENLABS)");
        Picker("Voice Model", () => SusuAiSettings.VoiceModels, () => SusuAiSettings.VoiceModel, v => SusuAiSettings.VoiceModel = v);

        Section("SUSU REPLIES IN");
        Choice(new[] { "SAME AS ME", "ENGLISH", "JAPANESE" }, new[] { "auto", "en", "ja" },
            () => SusuAiSettings.ReplyLanguage, v => SusuAiSettings.ReplyLanguage = v);

        Section("I SPEAK IN (MICROPHONE)");
        Choice(new[] { "DETECT", "PORTUGUESE", "ENGLISH", "JAPANESE" }, new[] { "", "pt", "en", "ja" },
            () => SusuAiSettings.MicLanguage, v => SusuAiSettings.MicLanguage = v);

        Section("VOICE AND BODY");
        Check("READ CHAT REPLIES ALOUD", () => SusuAiSettings.SpeakReplies, v => SusuAiSettings.SpeakReplies = v);
        Check("SHOW REPLIES WHEN HER VOICE IS READY", () => SusuAiSettings.WaitForVoice, v => SusuAiSettings.WaitForVoice = v);
        Check("SHOW AUTO-TALK TEXT OVER HER HEAD", () => SusuAiSettings.Balloon, v => SusuAiSettings.Balloon = v);
        Check("EXTRA MOTIONS WHILE IDLE", () => SusuAiSettings.IdleMotions, v => SusuAiSettings.IdleMotions = v);
    }

    /// <summary>Closes this window, starts a fresh conversation and opens the chat with Susu.</summary>
    void NewChatAndOpen()
    {
        Close();
        NewChat();
        var chat = SusuChatWindow.Instance;
        if (chat != null && !chat.IsOpen) chat.Toggle();
    }

    /// <summary>Forgets the conversation so far (chat window and model context).</summary>
    public static void NewChat()
    {
        if (SusuChatWindow.Instance != null) SusuChatWindow.Instance.NewChat();
        else if (SusuChat.Instance != null) SusuChat.Instance.ClearHistory();
    }
}
