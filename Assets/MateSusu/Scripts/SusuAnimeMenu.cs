using UnityEngine;
using UnityEngine.Events;

/// <summary>
/// The MyAnimeList window, opened from its own slice of the right-click radial menu (where the AI slice used to
/// be; AI settings now open from the chat window). It holds the anime companion's options: the profile link,
/// what it is doing (CHECK NOW), the MyAnimeList login, how many announcements a day and what to announce.
/// </summary>
public class SusuAnimeMenu : SusuSettingsWindow
{
    public static SusuAnimeMenu Instance { get; private set; }

    const string RadialTemplateId = "chat";
    const string RadialAfterId = "voices"; // right after the Voices slice when that one exists
    const string RadialId = "susu_anime";

    Sprite icon;

    protected override string WindowName => "AnimeMenuCanvas";
    protected override string Title => "MYANIMELIST";
    protected override string LogTag => "SusuAnimeMenu";
    protected override (string label, System.Action onClick) FooterLeft => ("CHECK NOW", () => SusuAnime.Instance?.CheckNow());

    void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(this); return; }
        Instance = this;
    }

    void OnDestroy()
    {
        if (SusuAnime.Instance != null) SusuAnime.Instance.StatusChanged -= Refresh;
        if (SusuMalAuth.Instance != null) SusuMalAuth.Instance.Changed -= Refresh;
    }

    protected override bool AfterBuild() =>
        AddRadialSlice<SusuAnimeRadialHook>(RadialTemplateId, RadialAfterId, RadialId, "Anime", GetIcon());

    protected override void BuildRows()
    {
        Section("MY PROFILE");
        TextField("MAL Profile", "Paste your link: myanimelist.net/profile/yourname", false, RowHeight, 200,
            () => SusuAiSettings.MalProfile, v => SusuAiSettings.MalProfile = v);
        StatusRow("MAL Status",
            () => SusuAnime.Instance != null ? SusuAnime.Instance.Status : "",
            null, null); // CHECK NOW is in the footer

        Section("LOGIN (PRIVATE LISTS, MARK AS WATCHED)");
        StatusRow("MAL Login",
            () => SusuMalAuth.Instance != null ? SusuMalAuth.Instance.Status : "",
            () => SusuMalAuth.Instance == null ? "LOG IN" : SusuMalAuth.Instance.LoggedIn ? "LOG OUT" : SusuMalAuth.Instance.Busy ? "CANCEL" : "LOG IN",
            () =>
            {
                var auth = SusuMalAuth.Instance;
                if (auth == null) return;
                if (auth.LoggedIn) auth.Logout();
                else if (auth.Busy) auth.CancelLogin();
                else auth.Login();
            });

        Section("TELL ME ABOUT");
        Check("NEW EPISODES", () => SusuAiSettings.MalEpisodes, v => SusuAiSettings.MalEpisodes = v);
        Check("ANIME NEWS", () => SusuAiSettings.MalNews, v => SusuAiSettings.MalNews = v);
        Check("NEWS SUMMARIES (GEMINI)", () => SusuAiSettings.MalSummaries, v => SusuAiSettings.MalSummaries = v);
        Check("NEW SEASONS", () => SusuAiSettings.MalSeasons, v => SusuAiSettings.MalSeasons = v);
        Check("ANIME WORD OF THE DAY (GEMINI)", () => SusuAiSettings.MalWordOfDay, v => SusuAiSettings.MalWordOfDay = v);
        Check("WEEKLY SUMMARY ON SUNDAYS", () => SusuAiSettings.MalWeekly, v => SusuAiSettings.MalWeekly = v);

        Section("ANNOUNCEMENTS PER DAY");
        Choice(new[] { "1", "3", "5", "10" }, new[] { "1", "3", "5", "10" },
            () => SusuAiSettings.MalDailyLimit.ToString(), v => SusuAiSettings.MalDailyLimit = int.Parse(v));
        Check("SAY IT OUT LOUD", () => SusuAiSettings.MalVoice, v => SusuAiSettings.MalVoice = v);
        Check("QUIET AT NIGHT (23:00 - 08:00)", () => SusuAiSettings.MalQuietNight, v => SusuAiSettings.MalQuietNight = v);

        if (SusuAnime.Instance != null) SusuAnime.Instance.StatusChanged += Refresh;
        if (SusuMalAuth.Instance != null) SusuMalAuth.Instance.Changed += Refresh;
    }

    /// <summary>White glyph drawn once: a TV screen with two antennae and a play triangle.</summary>
    Sprite GetIcon()
    {
        if (icon != null) return icon;
        const int n = 256;
        var tex = new Texture2D(n, n, TextureFormat.RGBA32, false) { name = "SusuAnimeIcon", wrapMode = TextureWrapMode.Clamp };
        var px = new Color32[n * n];
        for (int y = 0; y < n; y++)
        for (int x = 0; x < n; x++)
        {
            float fx = x + 0.5f - n / 2f, fy = y + 0.5f - n / 2f;
            // screen: rounded-box outline, a little below the middle
            float bx = Mathf.Abs(fx) - 70f, by = Mathf.Abs(fy + 14f) - 46f;
            float box = Mathf.Min(Mathf.Max(bx, by), 0f) + new Vector2(Mathf.Max(bx, 0f), Mathf.Max(by, 0f)).magnitude - 20f;
            float outline = Mathf.Clamp01(11f - Mathf.Abs(box));
            // antennae: two lines from the top of the screen to a point above it
            float antenna = 0f;
            if (fy > 50f && fy < 104f)
            {
                float t = (fy - 50f) / 54f;
                foreach (float side in new[] { -1f, 1f })
                {
                    float lx = side * Mathf.Lerp(6f, 40f, t);
                    antenna = Mathf.Max(antenna, Mathf.Clamp01(8f - Mathf.Abs(fx - lx)));
                }
            }
            // play triangle in the screen
            float tx = fx + 10f, ty = fy + 14f;
            float play = tx > -22f && tx < 32f && Mathf.Abs(ty) < (32f - tx) * 0.6f ? 1f : 0f;
            byte a = (byte)(255f * Mathf.Max(outline, Mathf.Max(antenna, play)));
            px[y * n + x] = new Color32(255, 255, 255, a);
        }
        tex.SetPixels32(px);
        tex.Apply();
        icon = Sprite.Create(tex, new Rect(0, 0, n, n), new Vector2(0.5f, 0.5f), 100f);
        icon.name = "SusuAnimeIcon";
        return icon;
    }
}

/// <summary>Attached to the Anime radial slice; every runtime copy wires its action to the MyAnimeList window.</summary>
public class SusuAnimeRadialHook : MonoBehaviour
{
    void Awake()
    {
        var b = GetComponent<Xamin.Button>();
        if (b == null) return;
        if (b.action == null) b.action = new UnityEvent();
        b.action.AddListener(() => SusuAnimeMenu.Instance?.Toggle());
    }
}
