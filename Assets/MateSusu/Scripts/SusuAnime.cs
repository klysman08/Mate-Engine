using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Networking;

/// <summary>
/// MyAnimeList companion. With a MyAnimeList profile set in the AI window, Susu reads the user's public "Watching"
/// list every hour while the app is open and tells them about:
/// - new episodes: air times come from AniList (which knows MyAnimeList ids) and the alert fires when one airs;
/// - news: each watched anime's news page on MyAnimeList.
/// Announcements show over her head with a short spoken line (limited per day, quiet at night) and always land in
/// the chat window with a link. The list also goes into her chat prompt, so she knows what the user is watching.
/// No login or API key: only public pages are read, gently (one request at a time, a pause between them).
/// State lives in persistentDataPath/MateSusu/myanimelist.json.
/// The extras (Gemini news summaries, the anime word of the day, new seasons, the weekly summary) are in
/// SusuAnime.Extras.cs.
/// </summary>
public partial class SusuAnime : MonoBehaviour
{
    public static SusuAnime Instance { get; private set; }

    const string ListUrl = "https://myanimelist.net/animelist/{0}/load.json?status=1&offset={1}"; // 1 = Watching
    const string ProfileUrl = "https://myanimelist.net/profile/";
    const string SiteUrl = "https://myanimelist.net";
    const string NewsUrl = "https://myanimelist.net/anime/{0}/_/news";
    const string AniListUrl = "https://graphql.anilist.co";
    const string UserAgent = "MateSusu/1.0 (desktop companion)";
    const int ListPage = 300; // load.json returns up to 300 entries per call

    [Tooltip("Minutes between two checks of the list and the news.")]
    [Min(15)] public float checkMinutes = 60f;
    [Tooltip("Minutes before trying again after MyAnimeList could not be reached.")]
    [Min(1)] public float retryMinutes = 10f;
    [Tooltip("Seconds between two requests to MyAnimeList.")]
    [Min(0.5f)] public float requestGap = 2f;
    [Tooltip("Most news pages read per check (the anime read longest ago go first).")]
    [Min(1)] public int newsPagesPerCheck = 20;
    [Tooltip("Most news items reported per check.")]
    [Min(1)] public int newsPerCheck = 6;
    [Tooltip("On the first check of an anime, news at most this old is still reported.")]
    public float freshDays = 3f;
    [Tooltip("Seconds between two announcements.")]
    public float announceGap = 25f;
    [Tooltip("Seconds the text stays over her head when there is no voice.")]
    public float balloonSeconds = 9f;

    public enum Kind { Episode, News, Season, Word, Weekly }

    [Serializable] public class Entry
    {
        public int id;
        public string title, titleEn, titleNative, url, image;
        public int watched, total;
        public bool airing;         // MyAnimeList says it is airing now
        public long updated;        // when the user last touched it on their list, unix seconds
        public int aired = -1;      // episodes aired so far (-1 = not known yet)
        public int nextEp;          // next episode to air (0 = none known)
        public long nextAt;         // when it airs, unix seconds
        public long newsCheckedAt;  // unix seconds, 0 = never
    }

    [Serializable] public class Notice
    {
        public long time;
        public Kind kind;
        public int animeId, newsId, episode;
        public string anime, text, url, image;
        public string summary; // Gemini's short summary of a news article
    }

    [Serializable] class State
    {
        public string user = "";
        public long lastCheck, retryAt;
        public string status = "";
        public List<Entry> entries = new List<Entry>();
        public List<int> seenNews = new List<int>();
        public List<Notice> notices = new List<Notice>();
        public int announceDay, announcedToday;

        // Extras
        public long lastSeasonCheck;
        public bool seasonsKnown;                                // the first season check is done (it reports nothing)
        public List<Sequel> sequels = new List<Sequel>();        // announced / airing seasons not on the user's list
        public int wordDay;                                      // yyyyMMdd of the last word of the day
        public List<int> wordAnime = new List<int>();            // anime the last words came from
        public string word = "";                                 // the last word, for the chat prompt
        public long weeklyAt;                                    // when the last weekly summary was given
    }

    class Announcement { public string balloon, spoken; }

    /// <summary>Raised when the status line or the list changes (AI window).</summary>
    public event Action StatusChanged;
    /// <summary>Raised for every new episode or news item.</summary>
    public event Action<Notice> NoticeAdded;

    State state = new State();
    bool extraBusy; // a word of the day, season check or weekly summary is under way
    readonly Queue<Announcement> announcements = new Queue<Announcement>();
    string currentUser = "", pendingUser;
    float pendingSince, nextAiringCheck, nextAnnounceAt;
    bool checking;

    public bool IsChecking => checking;
    public int WatchingCount => state.entries.Count;
    public IReadOnlyList<Notice> Notices => state.notices;

    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    static string StatePath => Path.Combine(Application.persistentDataPath, "MateSusu", "myanimelist.json");

    void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(this); return; }
        Instance = this;
        Load();
        currentUser = SusuAiSettings.MalUser;
        SusuAiSettings.Changed += OnSettingsChanged;
    }

    void OnDestroy()
    {
        SusuAiSettings.Changed -= OnSettingsChanged;
        if (Instance == this) Instance = null;
    }

    void OnSettingsChanged()
    {
        currentUser = SusuAiSettings.MalUser;
        if (!SusuAiSettings.MalNews) // turned off: the next time it is on, news is read as for the first time (no flood)
            foreach (var e in state.entries) e.newsCheckedAt = 0;
        StatusChanged?.Invoke();
    }

    /// <summary>One line for the AI window.</summary>
    public string Status
    {
        get
        {
            if (SusuAiSettings.MalProfile.Length > 0 && currentUser.Length == 0)
                return "That does not look like a MyAnimeList profile link.";
            if (currentUser.Length == 0) return "Paste your profile link, like myanimelist.net/profile/yourname";
            if (checking) return "Checking " + currentUser + "'s list...";
            if (currentUser != state.user) return "Waiting for you to finish typing...";
            return string.IsNullOrEmpty(state.status) ? "Not checked yet." : state.status;
        }
    }

    /// <summary>Checks the list and the news now (the "check now" button).</summary>
    public void CheckNow()
    {
        if (checking || currentUser.Length == 0) return;
        if (currentUser != state.user) SwitchUser(currentUser);
        StartCoroutine(Check());
    }

    void Update()
    {
        // A new profile was typed: start over with it once the typing has settled.
        if (currentUser != state.user)
        {
            if (currentUser != pendingUser) { pendingUser = currentUser; pendingSince = Time.unscaledTime; }
            else if (!checking && Time.unscaledTime - pendingSince > 2f) SwitchUser(currentUser);
            return;
        }
        if (state.user.Length == 0) return;
        WatchLogin();

        long now = Now;
        if (!checking && now >= Math.Max(state.lastCheck + (long)(checkMinutes * 60f), state.retryAt))
            StartCoroutine(Check());

        if (Time.unscaledTime >= nextAiringCheck)
        {
            nextAiringCheck = Time.unscaledTime + 10f;
            CheckAirings(now);
        }

        if (announcements.Count > 0 && Time.unscaledTime >= nextAnnounceAt && CanTalkNow())
            Deliver(announcements.Dequeue());

        if (!checking && !extraBusy && state.lastCheck > 0 && state.entries.Count > 0) StartExtras(now);
    }

    void SwitchUser(string user)
    {
        state = new State { user = user };
        announcements.Clear();
        extraBusy = false;
        StopAllCoroutines(); // a check or extra for the previous profile
        Save();
        StatusChanged?.Invoke();
        if (user.Length > 0) Debug.Log("[SusuAnime] Following MyAnimeList user '" + user + "'.");
    }

    // ---------- Checking ----------

    IEnumerator Check()
    {
        checking = true;
        string user = state.user;
        StatusChanged?.Invoke();
        try
        {
            // 1. The Watching list: through the API when logged in as this user (private lists too), else load.json
            var items = new List<MalItem>();
            bool fromApi = false;
            if (UseApi)
            {
                var res = new ListResult();
                yield return FetchApiList("watching", items, res);
                if (user != state.user) yield break;
                fromApi = res.ok;
                if (!fromApi)
                {
                    Debug.LogWarning($"[SusuAnime] API list failed ({res.code} {res.error}); reading the public list.");
                    items.Clear();
                }
            }
            for (int offset = 0; !fromApi; offset += ListPage)
            {
                var r = new Reply();
                yield return Get(string.Format(ListUrl, UnityWebRequest.EscapeURL(user), offset), r);
                if (user != state.user) yield break; // the profile changed meanwhile

                if (!r.Ok)
                {
                    if (r.code == 400) // no such user, or the list is private
                    {
                        var profile = new Reply();
                        yield return Get(ProfileUrl + UnityWebRequest.EscapeURL(user), profile);
                        Finish(profile.code == 404
                            ? "No MyAnimeList profile called \"" + user + "\"."
                            : user + "'s anime list is private, so Susu cannot read it.", false);
                    }
                    else Finish("Could not reach MyAnimeList (" + (r.error ?? r.code.ToString()) + "). Trying again soon.", true);
                    yield break;
                }

                MalItem[] page = ParseList(r.text);
                if (page == null) { Finish("MyAnimeList answered in an unexpected way. Trying again soon.", true); yield break; }
                items.AddRange(page);
                if (page.Length < ListPage || offset > 3000) break;
                yield return new WaitForSecondsRealtime(requestGap);
            }
            MergeList(items);

            // 2. Episodes (AniList)
            if (state.entries.Count > 0) yield return CheckEpisodes(user);
            if (user != state.user) yield break;

            // 3. News (each anime's MyAnimeList news page)
            var news = new List<Notice>();
            if (SusuAiSettings.MalNews) yield return CheckNews(user, news);
            if (user != state.user) yield break;

            Finish(string.Format("Checked at {0:HH:mm} - {1} anime watching{3} - next check {2:HH:mm}",
                DateTime.Now, state.entries.Count, DateTime.Now.AddMinutes(checkMinutes), fromApi ? " (logged in)" : ""), false);
            if (news.Count > 0) yield return SummarizeNews(user, news);
            if (user != state.user) yield break;
            ReportNews(news);
        }
        finally
        {
            checking = false;
            StatusChanged?.Invoke();
        }
    }

    void Finish(string status, bool retrySoon)
    {
        long now = Now;
        state.status = status;
        state.lastCheck = now;
        state.retryAt = retrySoon ? now + (long)(retryMinutes * 60f) : 0;
        if (retrySoon) state.lastCheck = now - (long)(checkMinutes * 60f); // due again at retryAt
        Save();
        if (retrySoon) Debug.LogWarning("[SusuAnime] " + status);
    }

    void MergeList(List<MalItem> items)
    {
        var old = new Dictionary<int, Entry>();
        foreach (var e in state.entries) old[e.id] = e;

        var fresh = new List<Entry>();
        foreach (var it in items)
        {
            if (it == null || it.anime_id <= 0) continue;
            if (!old.TryGetValue(it.anime_id, out var e)) e = new Entry { id = it.anime_id };
            e.title = Clean(it.anime_title);
            e.titleEn = Clean(it.anime_title_eng);
            e.url = string.IsNullOrEmpty(it.anime_url) ? "/anime/" + it.anime_id : it.anime_url;
            e.watched = it.num_watched_episodes;
            e.total = it.anime_num_episodes;
            e.airing = it.anime_airing_status == 1;
            e.updated = it.updated_at;
            if (!string.IsNullOrEmpty(it.anime_image_path)) e.image = it.anime_image_path;
            fresh.Add(e);
        }
        // Most relevant first (long "Watching" lists are full of shows left aside years ago): what airs now, then
        // what the user touched most recently. The prompt shows the top of this list.
        state.entries = fresh.OrderByDescending(e => e.airing).ThenByDescending(e => e.updated).ToList();
    }

    IEnumerator CheckEpisodes(string user)
    {
        const string query = "query($ids:[Int]){Page(perPage:50){media(idMal_in:$ids,type:ANIME){idMal status episodes " +
                             "title{native} nextAiringEpisode{episode airingAt}}}}";
        for (int start = 0; start < state.entries.Count; start += 50)
        {
            var ids = new StringBuilder();
            for (int i = start; i < Math.Min(start + 50, state.entries.Count); i++)
                ids.Append(ids.Length > 0 ? "," : "").Append(state.entries[i].id);
            string body = "{\"query\":\"" + query + "\",\"variables\":{\"ids\":[" + ids + "]}}";

            var r = new Reply();
            yield return Get(AniListUrl, r, body);
            if (user != state.user) yield break;
            if (!r.Ok) { Debug.LogWarning($"[SusuAnime] AniList failed ({r.code}): {r.error}"); yield break; } // keep the old times

            AniResponse reply = null;
            try { reply = JsonUtility.FromJson<AniResponse>(r.text); } catch (Exception) { }
            var media = reply?.data?.Page?.media;
            if (media == null) yield break;

            foreach (var m in media)
            {
                var e = state.entries.Find(x => x.id == m.idMal);
                if (e == null) continue;
                if (!string.IsNullOrEmpty(m.title?.native)) e.titleNative = m.title.native;

                int next = m.nextAiringEpisode != null ? m.nextAiringEpisode.episode : 0;
                int aired = next > 0 ? next - 1
                    : m.status == "FINISHED" && m.episodes > 0 ? m.episodes
                    : m.status == "NOT_YET_RELEASED" ? 0
                    : e.aired;

                // An episode aired since the last check (and the air-time alert did not catch it, e.g. the app was closed).
                if (e.aired >= 0 && aired > e.aired && aired > e.watched && SusuAiSettings.MalEpisodes) EpisodeOut(e, aired);
                e.aired = aired;
                e.nextEp = next;
                e.nextAt = next > 0 ? m.nextAiringEpisode.airingAt : 0;
            }
        }
    }

    /// <summary>Fires the alert when an episode's air time comes, without waiting for the next check.</summary>
    void CheckAirings(long now)
    {
        bool changed = false;
        foreach (var e in state.entries)
        {
            if (e.nextEp <= 0 || e.nextAt <= 0 || now < e.nextAt) continue;
            int ep = e.nextEp;
            e.nextEp = 0;
            e.nextAt = 0;
            changed = true;
            if (ep <= e.aired) continue;
            e.aired = ep;
            if (SusuAiSettings.MalEpisodes && ep > e.watched) EpisodeOut(e, ep);
        }
        if (changed) Save();
    }

    IEnumerator CheckNews(string user, List<Notice> found)
    {
        var order = state.entries.OrderBy(e => e.newsCheckedAt).ToList(); // stable: ties keep the relevance order
        var seen = new HashSet<int>(state.seenNews);

        for (int i = 0; i < order.Count && i < newsPagesPerCheck; i++)
        {
            var e = order[i];
            yield return new WaitForSecondsRealtime(requestGap);
            var r = new Reply();
            yield return Get(string.Format(NewsUrl, e.id), r);
            if (user != state.user) yield break;
            if (!r.Ok) { Debug.LogWarning($"[SusuAnime] News page of {e.id} failed ({r.code}): {r.error}"); continue; }

            bool first = e.newsCheckedAt == 0;
            e.newsCheckedAt = Now;
            foreach (var item in ParseNews(r.text))
            {
                if (!seen.Add(item.id)) continue;
                state.seenNews.Add(item.id);
                if (first && !IsRecent(item.date)) continue; // old news, already there before Susu was watching
                if (!AboutAnime(item.title, e)) continue;   // roundups that only mention it in passing
                if (found.Count >= newsPerCheck) continue;
                found.Add(new Notice
                {
                    time = Now, kind = Kind.News, animeId = e.id, newsId = item.id, anime = DisplayTitle(e),
                    text = item.title, url = SiteUrl + "/news/" + item.id, image = e.image,
                });
            }
        }
        if (state.seenNews.Count > 1500) state.seenNews.RemoveRange(0, state.seenNews.Count - 1500);
    }

    // ---------- Telling the user ----------

    void EpisodeOut(Entry e, int ep)
    {
        string title = DisplayTitle(e);
        int waiting = e.aired - e.watched;
        var n = new Notice
        {
            time = Now, kind = Kind.Episode, animeId = e.id, episode = ep, anime = title, url = SiteUrl + e.url, image = e.image,
            text = $"Episode {ep} of {title} is out!" + (waiting > 1 ? $" ({waiting} episodes waiting for you)" : ""),
        };
        AddNotice(n);
        bool ja = SusuAiSettings.ReplyLanguage == "ja";
        Queue(n.text, ja ? $"{SpokenTitle(e, true)}の第{ep}話が出たよ！一緒に見よう～" : $"Yay~ episode {ep} of {SpokenTitle(e, false)} just came out!");
    }

    void ReportNews(List<Notice> news)
    {
        string newsLine = pendingNewsLine; // Gemini's spoken line for this batch, if it wrote one
        pendingNewsLine = null;
        if (news.Count == 0) return;
        foreach (var n in news) AddNotice(n);

        bool ja = SusuAiSettings.ReplyLanguage == "ja";
        var firstAnime = state.entries.Find(x => x.id == news[0].animeId);
        string spokenTitle = firstAnime != null ? SpokenTitle(firstAnime, ja) : news[0].anime;
        var others = new HashSet<int>();
        foreach (var n in news) if (n.animeId != news[0].animeId) others.Add(n.animeId);

        if (!string.IsNullOrEmpty(newsLine))
            Queue(news.Count == 1 ? news[0].anime + ": " + news[0].text : $"Anime news: {news[0].text} (+{news.Count - 1} more in the chat)", newsLine);
        else if (news.Count == 1)
            Queue(news[0].anime + ": " + news[0].text,
                ja ? $"{spokenTitle}のニュースがあるよ！" : $"Ooh, there's news about {spokenTitle}!");
        else
            Queue($"Anime news: {news[0].text} (+{news.Count - 1} more in the chat)",
                ja ? (others.Count > 0 ? $"{spokenTitle}とか、アニメのニュースがいくつかあるよ！" : $"{spokenTitle}のニュースがいくつかあるよ！")
                   : (others.Count > 0 ? $"Ooh, there's news about {spokenTitle} and {others.Count} more of your anime!"
                                       : $"Ooh, there's some news about {spokenTitle}!"));
    }

    void AddNotice(Notice n)
    {
        state.notices.Add(n);
        if (state.notices.Count > 40) state.notices.RemoveRange(0, state.notices.Count - 40);
        Save();
        Debug.Log("[SusuAnime] " + n.text);
        var handle = SusuChatWindow.Instance != null ? SusuChatWindow.Instance.AddNotice(ChatText(n), n.url, n.image) : null;
        // Logged in: a new episode can be marked as watched right from its notice.
        if (handle != null && n.kind == Kind.Episode && CanUpdateList)
        {
            var e = state.entries.Find(x => x.id == n.animeId);
            int ep = n.episode;
            if (e != null && e.watched < ep) handle.SetAction($"MARK EP {ep} WATCHED", h => MarkWatched(e.id, ep, h));
        }
        NoticeAdded?.Invoke(n);
    }

    /// <summary>Queues the balloon + voice line, unless it is night or today's announcements are used up
    /// (the notice is in the chat either way).</summary>
    void Queue(string balloon, string spoken, bool counts = true)
    {
        if (QuietNow) return;
        if (!counts) { announcements.Enqueue(new Announcement { balloon = balloon, spoken = spoken }); return; }

        int today = int.Parse(DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        if (state.announceDay != today) { state.announceDay = today; state.announcedToday = 0; }
        if (state.announcedToday >= SusuAiSettings.MalDailyLimit) return;
        state.announcedToday++;
        Save();
        announcements.Enqueue(new Announcement { balloon = balloon, spoken = spoken });
    }

    static bool QuietNow
    {
        get
        {
            int hour = DateTime.Now.Hour;
            return SusuAiSettings.MalQuietNight && (hour >= 23 || hour < 8);
        }
    }

    bool CanTalkNow()
    {
        var tts = SusuTTS.Instance;
        if (tts != null && tts.IsSpeaking) return false;
        if (SusuState.InCustomDance) return false;
        if (SusuChat.Instance != null && SusuChat.Instance.IsBusy) return false;
        if (SusuChatWindow.Instance != null && SusuChatWindow.Instance.IsBusy) return false;
        return true;
    }

    void Deliver(Announcement a)
    {
        nextAnnounceAt = Time.unscaledTime + announceGap;
        var tts = SusuTTS.Instance;
        bool showText = SusuAiSettings.Balloon;
        string spoken = tts != null && tts.UsesAudioTags ? "[excited] " + a.spoken : a.spoken;

        // Text and voice together: the text waits for the voice (it falls back to text only if the voice fails).
        bool voicing = SusuAiSettings.MalVoice && tts != null && tts.Prepare(spoken,
            clip =>
            {
                if (SusuState.InCustomDance) { Destroy(clip); return; }
                if (showText) SusuSpeechBalloon.Show(a.balloon, clip.length + 2f);
                tts.PlayClip(clip, null, null, true);
            },
            error => { if (showText) SusuSpeechBalloon.Show(a.balloon, balloonSeconds); });
        if (!voicing && showText) SusuSpeechBalloon.Show(a.balloon, balloonSeconds);
    }

    // ---------- Chat context ----------

    /// <summary>What Susu knows about the user's anime, for her chat prompt ("" when there is nothing).</summary>
    public string PromptContext()
    {
        if (state.user.Length == 0 || state.user != currentUser || state.entries.Count == 0) return "";
        bool ja = SusuAiSettings.ReplyLanguage == "ja";
        bool ids = CanUpdateList; // ids let her name the anime when she updates the list
        var sb = new StringBuilder("Anime they are watching (from their MyAnimeList list. Bring it up only when it fits; " +
                                   "do not recite the list unprompted):");
        int shown = 0;
        foreach (var e in state.entries)
        {
            if (shown++ >= 20) break;
            sb.Append("\n- ");
            if (ids) sb.Append("[id ").Append(e.id).Append("] ");
            sb.Append(ja && !string.IsNullOrEmpty(e.titleNative) ? e.titleNative : DisplayTitle(e))
              .Append(": watched ").Append(e.watched);
            if (e.total > 0) sb.Append(" of ").Append(e.total);
            sb.Append(" episodes");
            int waiting = e.aired - e.watched;
            if (e.aired >= 0 && waiting > 0) sb.Append(", ").Append(waiting).Append(waiting == 1 ? " new episode" : " new episodes").Append(" waiting");
            if (e.nextEp > 0 && e.nextAt > 0)
                sb.Append(", episode ").Append(e.nextEp).Append(" airs ")
                  .Append(DateTimeOffset.FromUnixTimeSeconds(e.nextAt).ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture));
        }
        if (ids)
        {
            if (state.entries.Count > 20)
            {
                sb.Append("\nAlso on their Watching list (id: title, watched/total):");
                foreach (var e in state.entries.Skip(20).Take(150))
                    sb.Append("\n- ").Append(e.id).Append(": ").Append(DisplayTitle(e)).Append(", ").Append(e.watched)
                      .Append('/').Append(e.total > 0 ? e.total.ToString(CultureInfo.InvariantCulture) : "?");
            }
            sb.Append('\n').Append(ListRule);
        }

        if (!string.IsNullOrEmpty(state.word) && state.wordDay == Today)
            sb.Append("\nToday's anime word you taught them: ").Append(state.word);

        long since = Now - 3 * 86400;
        var recent = state.notices.FindAll(n => n.time >= since);
        if (recent.Count > 0)
        {
            sb.Append("\nAnime episodes and news you told them about recently:");
            for (int i = Math.Max(0, recent.Count - 6); i < recent.Count; i++)
                sb.Append("\n- ").Append(recent[i].kind == Kind.News ? recent[i].anime + ": " : "").Append(recent[i].text);
        }
        return sb.ToString();
    }

    // ---------- Titles ----------

    /// <summary>English title when there is one (the app is in English), else the MyAnimeList title.</summary>
    static string DisplayTitle(Entry e) => !string.IsNullOrEmpty(e.titleEn) ? e.titleEn : e.title ?? ("anime " + e.id);

    /// <summary>Short title to say aloud: "Frieren" for "Frieren: Beyond Journey's End"; Japanese script in Japanese.</summary>
    static string SpokenTitle(Entry e, bool japanese)
    {
        string t = japanese && !string.IsNullOrEmpty(e.titleNative) ? e.titleNative : DisplayTitle(e);
        int colon = t.IndexOfAny(new[] { ':', '：' });
        return colon >= 3 ? t.Substring(0, colon).Trim() : t;
    }

    static readonly Regex NonWord = new Regex(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);
    static readonly Regex Quoted = new Regex(@"'([^']{3,80})'|""([^""]{3,80})""", RegexOptions.Compiled);

    static string Norm(string s) => string.IsNullOrEmpty(s) ? "" : " " + NonWord.Replace(s.ToLowerInvariant(), " ").Trim() + " ";

    /// <summary>True when the headline is about this anime: one of its titles (or the part before ':') is in the
    /// headline, or the quoted title in the headline is part of one of its titles.</summary>
    static bool AboutAnime(string headline, Entry e)
    {
        string h = Norm(headline);
        var titles = new List<string>();
        foreach (var t in new[] { e.title, e.titleEn, e.titleNative })
        {
            if (string.IsNullOrEmpty(t)) continue;
            titles.Add(Norm(t));
            int colon = t.IndexOfAny(new[] { ':', '：' });
            if (colon >= 3) titles.Add(Norm(t.Substring(0, colon)));
        }
        foreach (var t in titles) if (t.Trim().Length >= 3 && h.Contains(t)) return true;
        foreach (Match m in Quoted.Matches(headline))
        {
            string q = Norm(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
            if (q.Trim().Length < 3) continue;
            foreach (var t in titles) if (t.Contains(q)) return true;
        }
        return false;
    }

    // ---------- Parsing ----------

#pragma warning disable 0649 // filled by JsonUtility
    [Serializable] class MalItem
    {
        public int anime_id, num_watched_episodes, anime_num_episodes, anime_airing_status;
        public long updated_at;
        public int status; // on the user's list: 1 watching, 2 completed, 3 on hold, 4 dropped, 6 plan to watch
        public string anime_image_path;
        public string anime_title, anime_title_eng, anime_url;
    }
    [Serializable] class MalList { public MalItem[] items; }

    [Serializable] class AniResponse { public AniData data; }
    [Serializable] class AniData { public AniPage Page; }
    [Serializable] class AniPage { public AniMedia[] media; }
    [Serializable] class AniMedia { public int idMal; public string status; public int episodes; public AniTitle title; public AniAiring nextAiringEpisode; }
    [Serializable] class AniTitle { public string native; }
    [Serializable] class AniAiring { public int episode; public long airingAt; }
#pragma warning restore 0649

    // Titles that are only digits ("86") come back as JSON numbers.
    static readonly Regex NumericTitle = new Regex(@"(""anime_title(?:_eng)?""\s*:\s*)(-?\d+(?:\.\d+)?)(\s*[,}])", RegexOptions.Compiled);

    static MalItem[] ParseList(string json)
    {
        json = (json ?? "").Trim();
        if (!json.StartsWith("[")) return null;
        try { return JsonUtility.FromJson<MalList>("{\"items\":" + NumericTitle.Replace(json, "$1\"$2\"$3") + "}")?.items ?? new MalItem[0]; }
        catch (Exception e) { Debug.LogWarning("[SusuAnime] Could not read the list: " + e.Message); return null; }
    }

    struct NewsItem { public int id; public string title, date; }

    static readonly Regex NewsBlock = new Regex(
        @"<p class=""spaceit""><a href=""/news/(\d+)""><strong>(.*?)</strong></a></p>.*?<p class=""lightLink spaceit"">\s*(.*?)\s+by\s",
        RegexOptions.Singleline | RegexOptions.Compiled);

    static List<NewsItem> ParseNews(string html)
    {
        var list = new List<NewsItem>();
        if (string.IsNullOrEmpty(html)) return list;
        foreach (Match m in NewsBlock.Matches(html))
            if (int.TryParse(m.Groups[1].Value, out int id))
                list.Add(new NewsItem { id = id, title = Clean(m.Groups[2].Value), date = Clean(m.Groups[3].Value) });
        return list;
    }

    /// <summary>MyAnimeList dates: "5 hours ago", "Today, 9:26 AM", "Yesterday, ...", "Jun 30, 9:26 AM" (this year)
    /// or "Oct 2, 2025 12:39 PM". Anything it cannot read counts as old.</summary>
    bool IsRecent(string text)
    {
        text = (text ?? "").Trim();
        if (text.EndsWith("ago", StringComparison.OrdinalIgnoreCase)) return true;
        if (text.StartsWith("Today", StringComparison.OrdinalIgnoreCase)) return true;
        if (text.StartsWith("Yesterday", StringComparison.OrdinalIgnoreCase)) return freshDays >= 1f;
        if (!DateTime.TryParseExact(text, new[] { "MMM d, yyyy h:mm tt", "MMM d, h:mm tt" }, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out var when)) return false;
        if (when > DateTime.Now.AddDays(2)) when = when.AddYears(-1); // "Dec 30" read in early January
        return (DateTime.Now - when).TotalDays <= freshDays;
    }

    static readonly Regex Tags = new Regex("<[^>]+>", RegexOptions.Compiled);

    static string Clean(string s) => string.IsNullOrEmpty(s) ? "" : WebUtility.HtmlDecode(Tags.Replace(s, "")).Trim();

    // ---------- Network ----------

    class Reply
    {
        public string text, error;
        public long code;
        public bool Ok => code == 200 && text != null;
    }

    static IEnumerator Get(string url, Reply into, string postJson = null)
    {
        UnityWebRequest req;
        if (postJson == null) req = UnityWebRequest.Get(url);
        else
        {
            req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST)
            {
                uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(postJson)),
                downloadHandler = new DownloadHandlerBuffer(),
            };
            req.SetRequestHeader("Content-Type", "application/json");
            req.SetRequestHeader("Accept", "application/json");
        }
        using (req)
        {
            req.timeout = 30;
            req.SetRequestHeader("User-Agent", UserAgent);
            yield return req.SendWebRequest();
            into.code = req.responseCode;
            into.text = req.downloadHandler != null ? req.downloadHandler.text : null;
            into.error = req.result == UnityWebRequest.Result.Success ? null : req.error;
        }
    }

    // ---------- Saved state ----------

    void Load()
    {
        try
        {
            if (File.Exists(StatePath)) state = JsonUtility.FromJson<State>(File.ReadAllText(StatePath)) ?? new State();
        }
        catch (Exception e) { Debug.LogWarning("[SusuAnime] Could not read the saved state: " + e.Message); state = new State(); }
        if (state.user == null) state.user = "";
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath));
            File.WriteAllText(StatePath, JsonUtility.ToJson(state));
        }
        catch (Exception e) { Debug.LogWarning("[SusuAnime] Could not save the state: " + e.Message); }
    }
}
