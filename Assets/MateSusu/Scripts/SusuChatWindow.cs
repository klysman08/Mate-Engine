using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

/// <summary>
/// The chat with Susu. A window in the app's own frame (cloned from the Alarm window, like Voices and AI):
/// messages as bubbles - yours on the right, hers on the left - that scroll, and one row at the bottom with
/// the text box, the microphone and send. The header has new chat, AI settings and close.
/// Her reply shows up together with her voice (unless that is turned off in AI settings); each reply keeps its
/// voice, and the speaker next to the bubble (or a click on the bubble) plays it again.
/// It talks to Google Gemini and replaces the old chat panel, whose local model is never started:
/// the radial "chat" slice and anything else that opens the old panel lands here.
/// </summary>
public class SusuChatWindow : MonoBehaviour
{
    public static SusuChatWindow Instance { get; private set; }

    const string WindowTemplate = "AlarmMenuCanvas";
    const string RadialId = "chat";
    const string OldPanelName = "ChatMenuPanel";
    const string LocalModelSettings = "= AI"; // settings section with the local model's prompt and context size

    // Message list, in the scroll content's units
    const float Margin = 18f, PadX = 18f, PadY = 12f, Gap = 12f, TopPad = 18f, FontSize = 23f, MaxBubble = 0.8f;
    // Bottom row and header buttons, in the window frame's units (650 x 950, origin at its centre)
    const float RowY = -390f, RowHeight = 84f, RoundButton = 62f, HeaderButton = 46f;
    // Voice: the longest a reply is held back waiting for it, the replay button, how many voices are kept
    const float VoiceWaitLimit = 25f, SpeakerSize = 34f;
    const int MaxVoiceClips = 40;
    // Anime cover inside notice bubbles (MyAnimeList covers are 192 x 272)
    const float CoverW = 72f, CoverH = 102f, CoverGap = 14f;
    // Action button inside notice bubbles (MARK EP 5 WATCHED, UNDO), at the bottom right
    const float ActionH = 40f, ActionGap = 10f, ActionPadX = 16f, ActionFont = 17f;

    static readonly Color MineColor = new Color(0.47f, 0.37f, 0.98f, 0.92f);
    static readonly Color HersColor = new Color(1f, 1f, 1f, 0.11f);
    static readonly Color ErrorColor = new Color(0.95f, 0.35f, 0.4f, 0.35f);
    static readonly Color WarningColor = new Color(1f, 0.72f, 0.2f, 0.32f); // quota and other notices
    static readonly Color NoticeColor = new Color(0.25f, 0.75f, 0.85f, 0.28f); // anime episodes and news
    static readonly Color ListeningColor = new Color(1f, 0.3f, 0.36f, 1f);
    static readonly Color BusyColor = new Color(1f, 0.78f, 0.25f, 1f);
    static readonly Color IdleColor = new Color(1f, 1f, 1f, 0.9f);
    static readonly Color SpeakerIdleColor = new Color(1f, 1f, 1f, 0.55f);
    static readonly Color SpeakerPlayingColor = new Color(0.72f, 0.64f, 1f, 1f);
    static readonly Color ActionColor = new Color(0.47f, 0.37f, 0.98f, 0.95f);

    const string Placeholder = "Message Susu...";

    class Message
    {
        public RectTransform bubble;
        public Image background;
        public TMP_Text text;
        public bool mine;

        // Her replies only
        public string spoken;       // the reply as written (audio tags included): what the voice reads
        public string waitingText;  // the reply held back until her voice is ready...
        public float revealBy;      // ...or until this time
        public AudioClip clip;      // her voice for it, kept to play again
        public bool loadingVoice;
        public Image speaker;

        // Notices only
        public RectTransform cover; // the anime's cover, left of the text
        public string body;         // the text without the "click to open" line
        public bool link;
        public RectTransform action;
        public TMP_Text actionLabel;
        public Button actionButton;
        public NoticeHandle handle;
    }

    /// <summary>A notice in the chat, to change its text or its action button later (MARK AS WATCHED, then UNDO).
    /// Does nothing once the notice is gone (new chat).</summary>
    public sealed class NoticeHandle
    {
        readonly Func<string> getText;
        readonly Action<string> setText;
        readonly Action<string, Action<NoticeHandle>> setAction;

        internal NoticeHandle(Func<string> getText, Action<string> setText, Action<string, Action<NoticeHandle>> setAction)
        {
            this.getText = getText;
            this.setText = setText;
            this.setAction = setAction;
        }

        public string Text => getText();
        public void SetText(string text) => setText(text);
        /// <summary>label null removes the button; onClick null shows it greyed out (e.g. "SAVING...").</summary>
        public void SetAction(string label, Action<NoticeHandle> onClick) => setAction(label, onClick);
    }

    static readonly Dictionary<string, Texture2D> covers = new Dictionary<string, Texture2D>();

    GameObject window, oldPanel;
    RectTransform content;
    ScrollRect scroll;
    TMP_InputField input;
    TMP_Text emptyHint;
    Image micImage;
    Button sendButton;
    readonly List<Message> messages = new List<Message>();
    readonly List<Message> voiced = new List<Message>(); // replies holding a clip, oldest first
    Message lastReply, pulsing, playing;
    int chatEpoch; // bumped by NewChat so late answers for a cleared chat are dropped
    bool busy, layoutDirty, stickToBottom;
    float nextRadialCheck, placeholderResetAt = -1f;
    Animator avatar;
    static readonly int IsTalking = Animator.StringToHash("isTalking");

    public bool IsOpen => window != null && window.activeSelf;
    public int MessageCount => messages.Count;
    public bool IsBusy => busy;

    void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(this); return; }
        Instance = this;
    }

    void OnDestroy()
    {
        var mic = SusuChatMic.Instance;
        if (mic != null)
        {
            mic.StateChanged -= OnMicState;
            mic.Heard -= OnMicHeard;
            mic.Problem -= Flash;
        }
        SusuAiSettings.Changed -= UpdateEmptyHint;
        GeminiQuota.Reached -= OnQuotaReached;
        ForgetVoices();
        if (Instance == this) Instance = null;
    }

    IEnumerator Start()
    {
        bool built = false;
        for (int attempt = 0; attempt < 60 && !built; attempt++)
        {
            built = BuildWindow();
            if (!built) yield return new WaitForSecondsRealtime(0.5f);
        }
        if (!built) { Debug.LogWarning("[SusuChat] Could not build the chat window (template not found)."); yield break; }
        RetireLocalModel();
    }

    void Update()
    {
        if (window == null) return;

        // The radial menu is rebuilt by other scripts now and then: keep its chat slice pointing here.
        if (Time.unscaledTime >= nextRadialCheck)
        {
            nextRadialCheck = Time.unscaledTime + 2f;
            TakeOverRadialSlice();
        }

        // A hotkey or another script opened the old panel: show this window instead.
        if (oldPanel != null && oldPanel.activeSelf)
        {
            oldPanel.SetActive(false);
            if (!IsOpen) Toggle();
        }

        // "..." breathes while she thinks and while her voice is being made.
        if (pulsing != null)
        {
            if (pulsing.text == null) pulsing = null;
            else pulsing.text.alpha = 0.55f + 0.35f * Mathf.Sin(Time.unscaledTime * 5f);
        }

        // Her voice is taking too long: show the reply anyway (the voice still plays if it arrives).
        if (lastReply != null && lastReply.waitingText != null && lastReply.revealBy > 0f && Time.unscaledTime >= lastReply.revealBy)
            Reveal(lastReply);

        if (placeholderResetAt > 0f && Time.unscaledTime >= placeholderResetAt)
        {
            placeholderResetAt = -1f;
            OnMicState(SusuChatMic.Instance != null ? SusuChatMic.Instance.Current : SusuChatMic.State.Idle);
        }
    }

    void LateUpdate()
    {
        if (!layoutDirty || !IsOpen) return;
        layoutDirty = false;
        Relayout();
        if (stickToBottom)
        {
            Canvas.ForceUpdateCanvases();
            scroll.verticalNormalizedPosition = 0f;
        }
    }

    // ---------- Open / close ----------

    public void Toggle()
    {
        if (window == null) return;
        bool open = !window.activeSelf;
        if (open)
        {
            foreach (var ma in Resources.FindObjectsOfTypeAll<MenuActions>())
            {
                if (!ma.gameObject.scene.IsValid()) continue;
                foreach (var e in ma.menuEntries)
                    if (e.menu != null && e.menu != window && e.menu.activeSelf) e.menu.SetActive(false);
            }
        }
        else if (SusuChatMic.Instance != null) SusuChatMic.Instance.Cancel();

        window.SetActive(open);
        if (open)
        {
            UpdateEmptyHint();
            layoutDirty = stickToBottom = true;
            input.ActivateInputField();
        }
    }

    public void Close()
    {
        if (IsOpen) Toggle();
    }

    void OpenAiSettings()
    {
        if (SusuAiMenu.Instance != null && !SusuAiMenu.Instance.IsOpen) SusuAiMenu.Instance.Toggle(); // closes this window
    }

    // ---------- Conversation ----------

    /// <summary>Sends a message to Susu. False when it is empty or she is still answering the last one.</summary>
    public bool Send(string text)
    {
        if (window == null || busy || string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();

        var chat = SusuChat.Instance;
        Add(text, true);
        var reply = Add("...", false);
        lastReply = pulsing = reply;
        stickToBottom = true;

        if (chat == null) { Fail(reply, "Chat is not available."); return true; }

        busy = true;
        sendButton.interactable = false;
        SetTalking(true); // kept while she thinks and while her voice plays
        int epoch = chatEpoch;
        bool streamText = !SusuAiSettings.WaitForVoice;
        chat.Chat(text, chat.BuildSystemPrompt(null),
            partial => { if (streamText && epoch == chatEpoch) SetText(reply, SusuTTS.StripAudioTags(SusuAnime.StripMarkers(partial))); },
            full => { if (epoch == chatEpoch) OnReply(reply, full, streamText); },
            error =>
            {
                if (epoch != chatEpoch) return;
                Fail(reply, error);
                Done();
                SetTalking(false);
            });
        return true;
    }

    /// <summary>Her full reply arrived. With "show replies when her voice is ready" the text waits for the voice
    /// (at most <see cref="VoiceWaitLimit"/> seconds) so both come together; otherwise the text is shown now.</summary>
    void OnReply(Message reply, string full, bool streamed)
    {
        // "{{watched:ID:N}}": she understood that the user watched an episode; update MyAnimeList and hide the marker.
        if (SusuAnime.Instance != null) SusuAnime.Instance.ApplyMarkers(full);
        full = SusuAnime.StripMarkers(full);
        reply.spoken = full;
        reply.waitingText = SusuTTS.StripAudioTags(full);
        var tts = SusuTTS.Instance;
        bool speak = tts != null && tts.WillSpeakReplies;
        if (streamed || !speak) Reveal(reply);
        else reply.revealBy = Time.unscaledTime + VoiceWaitLimit;

        int epoch = chatEpoch;
        bool voicing = speak && tts.Prepare(full,
            clip =>
            {
                if (epoch != chatEpoch || reply.bubble == null) { Destroy(clip); return; }
                Attach(reply, clip);
                Reveal(reply);
                if (reply == lastReply) PlayMessage(reply); // a late voice for an older reply is only kept
            },
            error =>
            {
                if (epoch != chatEpoch) return;
                Reveal(reply);
                if (!tts.IsSpeaking) SetTalking(false);
            });
        if (!voicing)
        {
            Reveal(reply);
            SetTalking(false);
        }
    }

    /// <summary>Shows a held-back reply, adds its replay button and lets the user send again.</summary>
    void Reveal(Message m)
    {
        if (m == null || m.waitingText == null) return;
        string text = m.waitingText;
        m.waitingText = null;
        SetText(m, text);
        AddSpeaker(m);
        Done();
    }

    void Done()
    {
        busy = false;
        if (sendButton != null) sendButton.interactable = true;
    }

    void Fail(Message m, string error)
    {
        bool quota = SusuChat.Instance != null && SusuChat.Instance.LastErrorWasQuota;
        if (m.background != null) m.background.color = quota ? WarningColor : ErrorColor;
        SetText(m, error);
    }

    // ---------- Her voice: play again ----------

    /// <summary>Speaker at the bubble's lower-right corner; the bubble itself is clickable too.</summary>
    void AddSpeaker(Message m)
    {
        if (m.speaker != null || m.bubble == null || string.IsNullOrEmpty(m.spoken)) return;
        var button = SusuUi.IconButton(m.bubble, "Hear Again", SusuUi.SpeakerIcon, SpeakerSize, () => ToggleVoice(m));
        var rect = (RectTransform)button.transform;
        rect.anchorMin = rect.anchorMax = new Vector2(1f, 0f);
        rect.pivot = new Vector2(0f, 0f);
        rect.anchoredPosition = new Vector2(8f, 0f);
        m.speaker = button.GetComponent<Image>();

        m.background.raycastTarget = true;
        var whole = m.bubble.gameObject.AddComponent<Button>();
        whole.transition = Selectable.Transition.None;
        whole.navigation = new Navigation { mode = Navigation.Mode.None };
        whole.onClick.AddListener(() => ToggleVoice(m));
        TintSpeaker(m);
    }

    void TintSpeaker(Message m)
    {
        if (m == null || m.speaker == null) return;
        m.speaker.color = m.loadingVoice ? BusyColor : playing == m ? SpeakerPlayingColor : SpeakerIdleColor;
    }

    /// <summary>Click on a reply: stops it if it is the one playing, else plays its voice (made now if it has none
    /// yet, e.g. replies sent while the voice was off).</summary>
    void ToggleVoice(Message m)
    {
        var tts = SusuTTS.Instance;
        if (tts == null || m.bubble == null) return;
        if (playing == m && tts.IsSpeaking) { tts.StopPlayback(); return; }
        if (m.clip != null) { PlayMessage(m); return; }
        if (m.loadingVoice) return;

        int epoch = chatEpoch;
        m.loadingVoice = true;
        bool started = tts.Prepare(m.spoken,
            clip =>
            {
                if (epoch != chatEpoch || m.bubble == null) { Destroy(clip); return; }
                m.loadingVoice = false;
                Attach(m, clip);
                PlayMessage(m);
            },
            error =>
            {
                if (epoch != chatEpoch) return;
                m.loadingVoice = false;
                TintSpeaker(m);
                if (error != SusuTTS.Cancelled) Flash("Could not make her voice this time.");
            });
        if (!started)
        {
            m.loadingVoice = false;
            Flash("Add an ElevenLabs or Gemini key in AI settings to hear Susu.");
        }
        TintSpeaker(m);
    }

    void PlayMessage(Message m)
    {
        var tts = SusuTTS.Instance;
        if (tts == null || m.clip == null) return;
        if (SusuState.InCustomDance) { Flash("Susu is dancing - she will talk after the dance."); return; }
        var before = playing;
        playing = m;
        TintSpeaker(before);
        TintSpeaker(m);
        tts.PlayClip(m.clip, null, () =>
        {
            if (playing == m) playing = null;
            TintSpeaker(m);
            if (!tts.IsSpeaking) SetTalking(false);
        });
    }

    /// <summary>Keeps the clip with its reply. Only the latest <see cref="MaxVoiceClips"/> are kept in memory;
    /// an older reply makes its voice again when clicked.</summary>
    void Attach(Message m, AudioClip clip)
    {
        if (m.clip != null && m.clip != clip) Destroy(m.clip);
        m.clip = clip;
        voiced.Remove(m);
        voiced.Add(m);
        while (voiced.Count > MaxVoiceClips)
        {
            int i = voiced[0] == playing ? 1 : 0;
            var old = voiced[i];
            voiced.RemoveAt(i);
            if (old.clip != null) Destroy(old.clip);
            old.clip = null;
        }
    }

    void ForgetVoices()
    {
        foreach (var m in voiced)
        {
            if (m.clip != null) Destroy(m.clip);
            m.clip = null;
        }
        voiced.Clear();
        playing = null;
    }

    /// <summary>Gemini voice or microphone ran out of free quota: tell the user in the chat (the chat's own quota
    /// errors already show up in the reply bubble).</summary>
    void OnQuotaReached(GeminiQuota.Service service, string message)
    {
        if (service == GeminiQuota.Service.Chat || window == null) return;
        var m = Add(message, false);
        if (m.background != null) m.background.color = WarningColor;
        stickToBottom = true;
        if (!IsOpen) Flash(message);
    }

    /// <summary>A notice from another feature (a new anime episode, anime news) on her side of the chat, in its own
    /// colour; a click opens its link in the browser. The handle changes it later (null when the chat is not built).</summary>
    public NoticeHandle AddNotice(string text, string url, string imageUrl = null)
    {
        if (window == null || string.IsNullOrEmpty(text)) return null;
        bool link = !string.IsNullOrEmpty(url);
        var m = Add(NoticeText(text, link), false);
        m.body = text;
        m.link = link;
        m.handle = new NoticeHandle(
            () => m.body,
            t => { if (m.bubble == null) return; m.body = t; SetText(m, NoticeText(t, m.link)); stickToBottom = true; },
            (label, onClick) => SetAction(m, label, onClick));
        if (m.background != null) m.background.color = NoticeColor;
        if (!string.IsNullOrEmpty(imageUrl)) AddCover(m, imageUrl);
        if (link)
        {
            m.background.raycastTarget = true;
            var button = m.bubble.gameObject.AddComponent<Button>();
            button.transition = Selectable.Transition.None;
            button.navigation = new Navigation { mode = Navigation.Mode.None };
            button.onClick.AddListener(() => Application.OpenURL(url));
        }
        stickToBottom = true;
        return m.handle;
    }

    static string NoticeText(string body, bool link) => link ? body + "\nClick to open on MyAnimeList" : body;

    /// <summary>The notice's button at the bubble's lower right (label null removes it).</summary>
    void SetAction(Message m, string label, Action<NoticeHandle> onClick)
    {
        if (m.bubble == null) return;
        if (string.IsNullOrEmpty(label))
        {
            if (m.action != null) Destroy(m.action.gameObject);
            m.action = null;
            m.actionLabel = null;
            m.actionButton = null;
        }
        else
        {
            if (m.action == null) BuildAction(m);
            m.actionLabel.text = label;
            m.actionButton.interactable = onClick != null;
            m.actionButton.onClick.RemoveAllListeners();
            if (onClick != null) m.actionButton.onClick.AddListener(() => onClick(m.handle));
        }
        UpdateTextInset(m);
        stickToBottom = true;
        layoutDirty = true;
    }

    void BuildAction(Message m)
    {
        var go = new GameObject("Action", typeof(RectTransform));
        go.transform.SetParent(m.bubble, false);
        go.layer = m.bubble.gameObject.layer;
        var rect = (RectTransform)go.transform;
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(1f, 0f);
        rect.anchoredPosition = new Vector2(-PadX, PadY);
        rect.sizeDelta = new Vector2(120f, ActionH);
        var bg = go.AddComponent<Image>();
        bg.sprite = SusuUi.Rounded(12);
        bg.type = Image.Type.Sliced;
        bg.color = Color.white;
        var button = go.AddComponent<Button>();
        button.targetGraphic = bg;
        button.navigation = new Navigation { mode = Navigation.Mode.None };
        var colors = button.colors;
        colors.normalColor = ActionColor;
        colors.highlightedColor = colors.selectedColor = new Color(0.6f, 0.52f, 1f, 1f);
        colors.pressedColor = new Color(0.38f, 0.3f, 0.85f, 1f);
        colors.disabledColor = new Color(1f, 1f, 1f, 0.18f);
        colors.fadeDuration = 0.08f;
        button.colors = colors;

        var labelGo = new GameObject("Label", typeof(RectTransform));
        labelGo.transform.SetParent(go.transform, false);
        labelGo.layer = go.layer;
        var lr = (RectTransform)labelGo.transform;
        lr.anchorMin = Vector2.zero;
        lr.anchorMax = Vector2.one;
        lr.offsetMin = lr.offsetMax = Vector2.zero;
        var tmp = labelGo.AddComponent<TextMeshProUGUI>();
        var font = SusuVoicesMenu.JapaneseFont();
        if (font != null) tmp.font = font;
        tmp.fontSize = ActionFont;
        tmp.fontStyle = FontStyles.Bold;
        tmp.color = Color.white;
        tmp.alignment = TextAlignmentOptions.Center;
        tmp.textWrappingMode = TextWrappingModes.NoWrap;
        tmp.richText = false;
        tmp.raycastTarget = false;

        m.action = rect;
        m.actionLabel = tmp;
        m.actionButton = button;
    }

    /// <summary>Keeps the text clear of the cover (left) and the action button (bottom).</summary>
    void UpdateTextInset(Message m)
    {
        if (m.text == null) return;
        ((RectTransform)m.text.transform).offsetMin = new Vector2(
            PadX + (m.cover != null ? CoverW + CoverGap : 0f),
            PadY + (m.action != null ? ActionH + ActionGap : 0f));
    }

    /// <summary>The anime's cover at the bubble's top-left, with rounded corners; the text moves right of it.
    /// Covers are downloaded once and kept on disk (persistentDataPath/MateSusu/covers).</summary>
    void AddCover(Message m, string url)
    {
        var frame = new GameObject("Cover", typeof(RectTransform));
        frame.transform.SetParent(m.bubble, false);
        frame.layer = m.bubble.gameObject.layer;
        var rect = (RectTransform)frame.transform;
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0f, 1f);
        rect.sizeDelta = new Vector2(CoverW, CoverH);
        rect.anchoredPosition = new Vector2(PadX, -PadY);
        var shape = frame.AddComponent<Image>();
        shape.sprite = SusuUi.Rounded(10);
        shape.type = Image.Type.Sliced;
        shape.color = new Color(1f, 1f, 1f, 0.08f); // placeholder until the picture arrives
        shape.raycastTarget = false;
        frame.AddComponent<Mask>().showMaskGraphic = true;

        var pictureGo = new GameObject("Picture", typeof(RectTransform));
        pictureGo.transform.SetParent(frame.transform, false);
        pictureGo.layer = frame.layer;
        var pr = (RectTransform)pictureGo.transform;
        pr.anchorMin = Vector2.zero;
        pr.anchorMax = Vector2.one;
        pr.offsetMin = pr.offsetMax = Vector2.zero;
        var picture = pictureGo.AddComponent<RawImage>();
        picture.raycastTarget = false;
        picture.enabled = false;

        m.cover = rect;
        UpdateTextInset(m);
        layoutDirty = true;
        StartCoroutine(LoadCover(url, tex =>
        {
            if (picture == null || tex == null) return;
            picture.texture = tex;
            picture.enabled = true;
            // Fill the frame without stretching: crop the longer side.
            float frameAspect = CoverW / CoverH, texAspect = (float)tex.width / tex.height;
            picture.uvRect = texAspect > frameAspect
                ? new Rect((1f - frameAspect / texAspect) * 0.5f, 0f, frameAspect / texAspect, 1f)
                : new Rect(0f, (1f - texAspect / frameAspect) * 0.5f, 1f, texAspect / frameAspect);
        }));
    }

    static IEnumerator LoadCover(string url, Action<Texture2D> done)
    {
        if (covers.TryGetValue(url, out var cached) && cached != null) { done(cached); yield break; }

        string path = Path.Combine(Application.persistentDataPath, "MateSusu", "covers", CoverFileName(url));
        byte[] bytes = null;
        try { if (File.Exists(path)) bytes = File.ReadAllBytes(path); } catch (Exception) { }

        if (bytes == null)
        {
            using (var req = UnityEngine.Networking.UnityWebRequest.Get(url))
            {
                req.timeout = 30;
                yield return req.SendWebRequest();
                if (req.result != UnityEngine.Networking.UnityWebRequest.Result.Success) { Debug.LogWarning("[SusuChat] Cover failed: " + req.error); yield break; }
                bytes = req.downloadHandler.data;
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, bytes);
            }
            catch (Exception e) { Debug.LogWarning("[SusuChat] Could not keep the cover: " + e.Message); }
        }

        if (covers.TryGetValue(url, out cached) && cached != null) { done(cached); yield break; } // loaded meanwhile
        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, name = "SusuCover" };
        if (bytes == null || !tex.LoadImage(bytes)) { Destroy(tex); yield break; }
        covers[url] = tex;
        done(tex);
    }

    static string CoverFileName(string url)
    {
        using (var md5 = System.Security.Cryptography.MD5.Create())
        {
            var hash = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(url));
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant() + ".img";
        }
    }

    /// <summary>Forgets the conversation: empties the window and the context sent to the model.</summary>
    public void NewChat()
    {
        if (SusuChat.Instance != null)
        {
            SusuChat.Instance.Cancel();
            SusuChat.Instance.ClearHistory();
        }
        chatEpoch++;
        if (SusuTTS.Instance != null) SusuTTS.Instance.Stop();
        ForgetVoices();
        foreach (var m in messages) if (m.bubble != null) Destroy(m.bubble.gameObject);
        messages.Clear();
        lastReply = pulsing = null;
        Done();
        SetTalking(false);
        UpdateEmptyHint();
        layoutDirty = stickToBottom = true;
        if (IsOpen && input != null) input.ActivateInputField();
        Debug.Log("[SusuChat] New chat session.");
    }

    void SetTalking(bool talking)
    {
        if (avatar == null || !avatar.isActiveAndEnabled) avatar = SusuClipPlayer.FindAvatarAnimator();
        if (avatar == null) return;
        foreach (var p in avatar.parameters)
            if (p.nameHash == IsTalking) { avatar.SetBool(IsTalking, talking); return; }
    }

    // ---------- Messages ----------

    Message Add(string text, bool mine)
    {
        var go = new GameObject(mine ? "Me" : "Susu", typeof(RectTransform));
        go.transform.SetParent(content, false);
        go.layer = content.gameObject.layer;
        var rect = (RectTransform)go.transform;
        rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 1f);
        rect.pivot = new Vector2(mine ? 1f : 0f, 1f); // grows from its own side

        var bg = go.AddComponent<Image>();
        bg.sprite = SusuUi.Rounded();
        bg.type = Image.Type.Sliced;
        bg.color = mine ? MineColor : HersColor;
        bg.raycastTarget = false;

        var textGo = new GameObject("Text", typeof(RectTransform));
        textGo.transform.SetParent(go.transform, false);
        textGo.layer = go.layer;
        var tr = (RectTransform)textGo.transform;
        tr.anchorMin = Vector2.zero;
        tr.anchorMax = Vector2.one;
        tr.offsetMin = new Vector2(PadX, PadY);
        tr.offsetMax = new Vector2(-PadX, -PadY);
        var tmp = textGo.AddComponent<TextMeshProUGUI>();
        var font = SusuVoicesMenu.JapaneseFont();
        if (font != null) tmp.font = font;
        tmp.fontSize = FontSize;
        tmp.color = Color.white;
        tmp.alignment = TextAlignmentOptions.TopLeft;
        tmp.textWrappingMode = TextWrappingModes.Normal;
        tmp.richText = false;
        tmp.raycastTarget = false;
        tmp.text = text;

        var m = new Message { bubble = rect, background = bg, text = tmp, mine = mine };
        messages.Add(m);
        if (emptyHint != null) emptyHint.gameObject.SetActive(false);
        layoutDirty = true;
        return m;
    }

    void SetText(Message m, string text)
    {
        if (m == null || m.text == null) return;
        // Follow the reply as it grows only when the user has not scrolled up to read something.
        stickToBottom = scroll == null || scroll.verticalNormalizedPosition <= 0.02f || content.rect.height <= ((RectTransform)scroll.transform).rect.height;
        if (pulsing == m) { pulsing = null; m.text.alpha = 1f; }
        m.text.text = string.IsNullOrEmpty(text) ? "..." : text;
        layoutDirty = true;
    }

    float ContentWidth()
    {
        float w = ((RectTransform)content.parent).rect.width;
        return w > 100f ? w : 633f;
    }

    void Relayout()
    {
        float width = ContentWidth();
        float maxText = width * MaxBubble - 2f * PadX;
        float y = TopPad;
        foreach (var m in messages)
        {
            float coverSpace = m.cover != null ? CoverW + CoverGap : 0f;
            float textMax = maxText - coverSpace;
            Vector2 pref = m.text.GetPreferredValues(m.text.text, textMax, 0f);
            float w = Mathf.Min(textMax, Mathf.Ceil(pref.x) + 1f) + 2f * PadX + coverSpace;
            float actionSpace = 0f;
            if (m.action != null && m.actionLabel != null)
            {
                float actionW = Mathf.Ceil(m.actionLabel.GetPreferredValues(m.actionLabel.text).x) + 2f * ActionPadX;
                m.action.sizeDelta = new Vector2(actionW, ActionH);
                w = Mathf.Max(w, actionW + 2f * PadX + coverSpace); // never over the cover
                actionSpace = ActionH + ActionGap;
            }
            float h = Mathf.Max(Mathf.Ceil(pref.y) + actionSpace, m.cover != null ? CoverH : 0f) + 2f * PadY;
            m.bubble.sizeDelta = new Vector2(w, h);
            m.bubble.anchoredPosition = new Vector2(m.mine ? width * 0.5f - Margin : -width * 0.5f + Margin, -y);
            y += h + Gap;
        }
        content.sizeDelta = new Vector2(content.sizeDelta.x, Mathf.Max(y + TopPad, 10f));
    }

    void UpdateEmptyHint()
    {
        if (emptyHint == null) return;
        emptyHint.gameObject.SetActive(messages.Count == 0);
        bool hasKey = SusuAiSettings.GeminiKey.Length > 0;
        emptyHint.text = hasKey
            ? "Say hi to Susu!\n<size=75%>Type below, or tap the microphone and talk.</size>"
            : "Susu needs a Gemini API key to chat.\n<size=75%>Get one free at aistudio.google.com, then open AI settings (the sliders button above) and paste it.</size>";
    }

    // ---------- Microphone ----------

    void OnMicState(SusuChatMic.State s)
    {
        if (micImage != null)
            micImage.color = s == SusuChatMic.State.Listening ? ListeningColor : s == SusuChatMic.State.Transcribing ? BusyColor : IdleColor;
        SetPlaceholder(s == SusuChatMic.State.Listening ? "Listening... tap the mic again to send"
            : s == SusuChatMic.State.Transcribing ? "Transcribing..." : Placeholder);
        placeholderResetAt = -1f;
    }

    void OnMicHeard(string text)
    {
        if (!IsOpen) return;
        // Still waiting for her last answer: leave the text in the box instead of losing it.
        if (!Send(text)) input.text = text;
    }

    void Flash(string message)
    {
        SetPlaceholder(message);
        placeholderResetAt = Time.unscaledTime + 3f;
    }

    void SetPlaceholder(string text)
    {
        if (input != null && input.placeholder is TMP_Text t) t.text = text;
    }

    // ---------- Window ----------

    bool BuildWindow()
    {
        var template = SusuVoicesMenu.FindSceneObject(WindowTemplate);
        if (template == null) return false;

        // The template canvas is inactive in the scene, so the copy starts inactive too and none of its
        // scripts (localisation, alarm UI) run before they are stripped.
        window = Instantiate(template, template.transform.parent);
        window.name = "ChatWindowCanvas";
        window.SetActive(false);

        foreach (var mb in window.GetComponentsInChildren<MonoBehaviour>(true))
            if (mb != null && mb.GetType().Name == "LocalizeStringEvent") DestroyImmediate(mb);

        var outer = window.transform.Find("OuterMenuAlarm") as RectTransform;
        var main = window.transform.Find("MainMenuAlarm") as RectTransform;
        if (outer == null || main == null) { Debug.LogWarning("[SusuChat] Alarm window layout changed."); return true; }
        outer.name = "OuterMenuChat";
        main.name = "MainMenuChat";

        var title = outer.Find("Header/TitleText")?.GetComponent<TMP_Text>();
        if (title != null) title.text = "SUSU";

        // Header: new chat, AI settings, close - on the title's line, at the right edge.
        // (Plain local offsets: world positions are meaningless while the cloned canvas is still inactive.)
        float headerY = title != null
            ? title.transform.parent.localPosition.y + title.transform.localPosition.y
            : outer.rect.height * 0.5f - 46f;
        float right = outer.rect.width * 0.5f - 30f - HeaderButton * 0.5f;
        PlaceHeader(SusuUi.IconButton(outer, "Close", SusuUi.CloseIcon, HeaderButton, Close), right, headerY);
        PlaceHeader(SusuUi.IconButton(outer, "AI Settings", SusuUi.SettingsIcon, HeaderButton, OpenAiSettings), right - (HeaderButton + 10f), headerY);
        PlaceHeader(SusuUi.IconButton(outer, "New Chat", SusuUi.NewChatIcon, HeaderButton, NewChat), right - 2f * (HeaderButton + 10f), headerY);

        // Bottom row instead of the footer buttons: text box, microphone, send.
        var footer = outer.Find("Footer");
        if (footer != null)
            foreach (Transform child in footer) child.gameObject.SetActive(false);

        float half = outer.rect.width * 0.5f - 25f;
        float sendX = half - RoundButton * 0.5f;
        float micX = sendX - RoundButton - 8f;
        float inputRight = micX - RoundButton * 0.5f - 10f;

        input = SusuUi.Input(outer, "Chat Input", Placeholder, FontSize, true, false);
        var inputRect = (RectTransform)input.transform;
        inputRect.sizeDelta = new Vector2(inputRight + half, RowHeight);
        inputRect.anchoredPosition = new Vector2((inputRight - half) * 0.5f, RowY);
        input.characterLimit = 2000;
        input.onSubmit.AddListener(SubmitInput);

        var micButton = SusuUi.IconButton(outer, "Mic", SusuUi.MicIcon, RoundButton, ToggleMic);
        ((RectTransform)micButton.transform).anchoredPosition = new Vector2(micX, RowY);
        micButton.transition = Selectable.Transition.None; // its colour shows the microphone state
        micImage = micButton.GetComponent<Image>();

        sendButton = SusuUi.IconButton(outer, "Send", SusuUi.SendIcon, RoundButton, () => SubmitInput(input.text));
        ((RectTransform)sendButton.transform).anchoredPosition = new Vector2(sendX, RowY);

        // Message list: we place the bubbles ourselves.
        scroll = main.GetComponent<ScrollRect>();
        content = main.Find("Viewport/Content") as RectTransform;
        if (content == null || scroll == null) { Debug.LogWarning("[SusuChat] Alarm window layout changed."); return true; }

        var old = new List<GameObject>();
        foreach (Transform child in content) old.Add(child.gameObject);
        foreach (var go in old) DestroyImmediate(go);
        foreach (var lg in content.GetComponents<LayoutGroup>()) lg.enabled = false;
        var fitter = content.GetComponent<ContentSizeFitter>();
        if (fitter != null) fitter.enabled = false;
        content.sizeDelta = new Vector2(0f, 10f);
        scroll.horizontal = false;

        if (title != null)
        {
            var hintGo = Instantiate(title.gameObject, main);
            hintGo.name = "Empty Hint";
            var hr = (RectTransform)hintGo.transform;
            hr.localScale = Vector3.one;
            hr.anchorMin = hr.anchorMax = hr.pivot = new Vector2(0.5f, 0.5f);
            hr.sizeDelta = new Vector2(480f, 200f);
            hr.anchoredPosition = Vector2.zero;
            emptyHint = hintGo.GetComponent<TMP_Text>();
            emptyHint.alignment = TextAlignmentOptions.Center;
            emptyHint.enableAutoSizing = false;
            emptyHint.fontSize = 26f;
            emptyHint.characterSpacing = 0f;
            emptyHint.fontStyle = FontStyles.Normal;
            emptyHint.textWrappingMode = TextWrappingModes.Normal;
            emptyHint.richText = true;
            emptyHint.alpha = 0.6f;
            emptyHint.raycastTarget = false;
        }

        foreach (var ma in Resources.FindObjectsOfTypeAll<MenuActions>())
        {
            if (!ma.gameObject.scene.IsValid() || ma.menuEntries.Exists(e => e.menu == window)) continue;
            ma.menuEntries.Add(new MenuEntry { menu = window, blockMovement = true });
        }

        var mic = SusuChatMic.Instance;
        if (mic != null)
        {
            mic.StateChanged += OnMicState;
            mic.Heard += OnMicHeard;
            mic.Problem += Flash;
        }
        SusuAiSettings.Changed += UpdateEmptyHint;
        GeminiQuota.Reached += OnQuotaReached;
        UpdateEmptyHint();

        Debug.Log("[SusuChat] Chat window ready.");
        return true;
    }

    static void PlaceHeader(Button b, float x, float y) => ((RectTransform)b.transform).anchoredPosition = new Vector2(x, y);

    void SubmitInput(string text)
    {
        // Shift+Enter is a new line, not a send.
        if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)) return;
        if (Send(text)) input.text = "";
        input.ActivateInputField();
    }

    void ToggleMic()
    {
        if (SusuChatMic.Instance != null) SusuChatMic.Instance.Toggle();
        input.ActivateInputField();
    }

    // ---------- Replacing the old chat and its local model ----------

    /// <summary>The old panel holds the local LLM (LLMUnity). It is never shown again, its model objects are
    /// switched off so nothing loads even if the panel gets activated, and its settings section is hidden.</summary>
    void RetireLocalModel()
    {
        oldPanel = SusuVoicesMenu.FindSceneObject(OldPanelName);
        if (oldPanel != null)
        {
            oldPanel.SetActive(false);
            foreach (var mb in oldPanel.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                string ns = mb.GetType().Namespace ?? "";
                if (ns == "LLMUnity" || ns == "LLMUnitySamples") mb.gameObject.SetActive(false);
            }
        }
        var section = SusuVoicesMenu.FindSceneObject(LocalModelSettings);
        if (section != null) section.SetActive(false);
        TakeOverRadialSlice();
    }

    /// <summary>Points the radial menu's chat slice at this window.</summary>
    void TakeOverRadialSlice()
    {
        foreach (var selector in Resources.FindObjectsOfTypeAll<Xamin.CircleSelector>())
        {
            if (!selector.gameObject.scene.IsValid() || selector.Buttons == null) continue;
            foreach (var b in selector.Buttons)
            {
                if (b == null || SusuVoicesMenu.IdOf(b) != RadialId || b.GetComponent<SusuChatRadialHook>() != null) continue;
                b.GetComponent<Xamin.Button>().action = new UnityEvent(); // drop "show the old panel"
                // The selector instantiates copies of its buttons each time it opens; the hook re-attaches the action.
                b.AddComponent<SusuChatRadialHook>();
                Debug.Log("[SusuChat] Radial chat slice now opens the new chat window.");
            }
        }
    }
}

/// <summary>Attached to the radial chat slice; every runtime copy wires its action to the chat window.</summary>
public class SusuChatRadialHook : MonoBehaviour
{
    void Awake()
    {
        var b = GetComponent<Xamin.Button>();
        if (b == null) return;
        if (b.action == null) b.action = new UnityEvent();
        b.action.AddListener(() => SusuChatWindow.Instance?.Toggle());
    }
}
