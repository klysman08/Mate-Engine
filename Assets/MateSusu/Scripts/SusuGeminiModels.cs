using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Networking;

/// <summary>
/// The chat models offered in the AI window, read from Gemini's model list (GET /v1beta/models) instead of being
/// written into the app. Only text models newer than <see cref="MinVersion"/> that can generateContent are kept
/// (no TTS, image, embedding or live-audio variants), newest first, Pro before Flash before Flash-Lite and stable
/// before preview. The last list is saved, so the dropdown is filled at once on the next launch and works offline.
/// It is fetched again at start-up and whenever the Gemini key changes.
/// </summary>
public class SusuGeminiModels : MonoBehaviour
{
    public static SusuGeminiModels Instance { get; private set; }

    /// <summary>Only models above this version are listed (3.5 itself is not).</summary>
    public const float MinVersion = 3.5f;

    const string ListUrl = "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000";
    const string CachePref = "MateSusu.AI.GeminiModels"; // "id|label\n..."

    /// <summary>Raised when the list changes (after a fetch).</summary>
    public static event Action Changed;

    /// <summary>Used until the first list arrives (no key yet, offline on the first run).</summary>
    static readonly SusuAiSettings.Option[] Fallback =
    {
        new SusuAiSettings.Option("gemini-3.8-flash", "Gemini 3.8 Flash"),
        new SusuAiSettings.Option("gemini-3.6-flash", "Gemini 3.6 Flash"),
    };

    static SusuAiSettings.Option[] cached;

    /// <summary>The models to offer: the last list fetched, else the fallback.</summary>
    public static SusuAiSettings.Option[] Options
    {
        get
        {
            if (cached == null) cached = Load();
            return cached.Length > 0 ? cached : Fallback;
        }
    }

    /// <summary>What the last fetch said ("" when fine), shown under the dropdown.</summary>
    public static string Status { get; private set; } = "";

    public static bool Busy { get; private set; }

    string fetchedWithKey;

    void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(this); return; }
        Instance = this;
        SusuAiSettings.Changed += OnSettingsChanged;
    }

    void OnDestroy()
    {
        SusuAiSettings.Changed -= OnSettingsChanged;
        if (Instance == this) Instance = null;
    }

    void Start() => Refresh();

    void OnSettingsChanged()
    {
        if (SusuAiSettings.GeminiKey != fetchedWithKey) Refresh();
    }

    /// <summary>Asks Gemini for its model list again (no-op without a key or while a fetch is running).</summary>
    public void Refresh()
    {
        string key = SusuAiSettings.GeminiKey;
        fetchedWithKey = key;
        if (string.IsNullOrEmpty(key) || Busy) return;
        StartCoroutine(Fetch(key));
    }

    IEnumerator Fetch(string key)
    {
        Busy = true;
        Status = "Looking for the newest Gemini models...";
        Changed?.Invoke();

        string body = null, error = null;
        using (var req = UnityWebRequest.Get(ListUrl))
        {
            req.timeout = 20;
            req.SetRequestHeader("x-goog-api-key", key);
            yield return req.SendWebRequest();
            if (req.result == UnityWebRequest.Result.Success) body = req.downloadHandler.text;
            else error = $"{req.responseCode} {req.error}";
        }
        Busy = false;

        if (body == null)
        {
            Status = "Could not read Gemini's model list (" + error + "). Showing the last one known.";
            Debug.LogWarning("[SusuAI] " + Status);
            Changed?.Invoke();
            yield break;
        }

        ModelList list = null;
        try { list = JsonUtility.FromJson<ModelList>(body); } catch (Exception) { }
        var options = Pick(list?.models);
        if (options.Length == 0)
        {
            Status = $"Gemini listed no chat model newer than {MinVersion.ToString(CultureInfo.InvariantCulture)}. Showing the last one known.";
            Debug.LogWarning("[SusuAI] " + Status);
            Changed?.Invoke();
            yield break;
        }

        cached = options;
        Save(options);
        Status = "";
        Debug.Log($"[SusuAI] {options.Length} Gemini chat models: {string.Join(", ", options.Select(o => o.id))}");
        Changed?.Invoke();
    }

    // ---------- Filtering and ordering ----------

    static readonly Regex NameRx = new Regex(@"^gemini-(\d+)(?:\.(\d+))?-(.+)$", RegexOptions.IgnoreCase);
    static readonly string[] NotChat =
        { "tts", "image", "embedding", "live", "audio", "computer-use", "robotics", "veo", "imagen", "aqa", "learnlm" };

    static SusuAiSettings.Option[] Pick(ApiModel[] models)
    {
        if (models == null) return new SusuAiSettings.Option[0];
        var found = new List<(SusuAiSettings.Option option, float version, int tier, bool preview)>();
        var seen = new HashSet<string>();
        foreach (var m in models)
        {
            if (m == null || string.IsNullOrEmpty(m.name)) continue;
            if (m.supportedGenerationMethods == null || !m.supportedGenerationMethods.Contains("generateContent")) continue;

            string id = m.name.StartsWith("models/") ? m.name.Substring(7) : m.name;
            var match = NameRx.Match(id);
            if (!match.Success) continue;
            string rest = match.Groups[3].Value.ToLowerInvariant();
            if (NotChat.Any(w => rest.Contains(w))) continue;

            float version = float.Parse(match.Groups[1].Value + "." + (match.Groups[2].Success ? match.Groups[2].Value : "0"),
                CultureInfo.InvariantCulture);
            if (version <= MinVersion + 0.0001f || !seen.Add(id)) continue;

            int tier = rest.StartsWith("pro") ? 0 : rest.StartsWith("flash-lite") ? 2 : rest.StartsWith("flash") ? 1 : 3;
            bool preview = rest.Contains("preview") || rest.Contains("exp");
            string label = string.IsNullOrWhiteSpace(m.displayName) ? id : m.displayName.Trim();
            if (preview && label.IndexOf("preview", StringComparison.OrdinalIgnoreCase) < 0) label += " (preview)";
            found.Add((new SusuAiSettings.Option(id, label), version, tier, preview));
        }
        return found
            .OrderByDescending(f => f.version)
            .ThenBy(f => f.tier)
            .ThenBy(f => f.preview)
            .ThenBy(f => f.option.id.Length) // "gemini-3.8-flash" before its dated variants
            .Select(f => f.option)
            .ToArray();
    }

    // ---------- Cache ----------

    static SusuAiSettings.Option[] Load()
    {
        string text = PlayerPrefs.GetString(CachePref, "");
        var list = new List<SusuAiSettings.Option>();
        foreach (var line in text.Split('\n'))
        {
            int bar = line.IndexOf('|');
            if (bar > 0) list.Add(new SusuAiSettings.Option(line.Substring(0, bar), line.Substring(bar + 1)));
        }
        return list.ToArray();
    }

    static void Save(SusuAiSettings.Option[] options)
    {
        PlayerPrefs.SetString(CachePref, string.Join("\n", options.Select(o => o.id + "|" + o.label.Replace("\n", " "))));
        PlayerPrefs.Save();
    }

#pragma warning disable 0649 // filled by JsonUtility
    [Serializable] class ModelList { public ApiModel[] models; }
    [Serializable] class ApiModel { public string name; public string displayName; public string[] supportedGenerationMethods; }
#pragma warning restore 0649
}
