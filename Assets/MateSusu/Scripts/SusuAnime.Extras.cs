using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Networking;

/// <summary>
/// The MyAnimeList companion's extras, run between the hourly checks:
/// - Gemini reads each news article and writes a short summary (and the line Susu says about it);
/// - once a day, a Japanese word tied to one of the anime being watched (Gemini);
/// - once a day, the sequels of anime the user watched or finished are looked up on AniList: a newly announced
///   season, or one that starts airing, is reported (the first look only learns what already exists);
/// - on Sundays, a summary of the anime week.
/// Everything lands in the chat with the anime's cover; the per-day limit and quiet nights apply to what Susu says.
/// </summary>
public partial class SusuAnime
{
    const string AllListUrl = "https://myanimelist.net/animelist/{0}/load.json?status=7&offset={1}"; // 7 = every list
    const string ArticleUrl = "https://myanimelist.net/news/{0}";

    [Header("Extras")]
    [Tooltip("Hours between two looks for new seasons.")]
    [Min(1)] public float seasonHours = 24f;
    [Tooltip("Most watched / finished anime whose sequels are looked up (the most recently updated first).")]
    [Min(10)] public int seasonParents = 400;
    [Tooltip("The word of the day comes from this hour on.")]
    [Range(0, 23)] public int wordFromHour = 9;
    [Tooltip("The weekly summary comes on Sunday from this hour on.")]
    [Range(0, 23)] public int weeklyFromHour = 10;

    /// <summary>A season (sequel) of an anime on the user's list that is announced or airing and not on the list itself.</summary>
    [Serializable] public class Sequel
    {
        public int id, parentId, year, month, day;
        public string title, titleNative, parentTitle, image, format, status;
    }

    string pendingNewsLine; // Gemini's spoken line for the news batch being reported
    float wordRetryAt;

    static int Today => int.Parse(DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
    static bool InJapanese => SusuAiSettings.ReplyLanguage == "ja";
    static string Lang => InJapanese ? "Japanese" : "English";

    /// <summary>The chat bubble's text for a notice: headline, then Gemini's summary.</summary>
    static string ChatText(Notice n)
    {
        string head = n.kind == Kind.News ? n.anime + ": " + n.text : n.text;
        return string.IsNullOrEmpty(n.summary) ? head : head + "\n\n" + n.summary;
    }

    /// <summary>Starts the next extra that is due (one at a time).</summary>
    void StartExtras(long now)
    {
        var t = DateTime.Now;
        bool gemini = SusuChat.Instance != null && SusuChat.Instance.HasKey;
        if (SusuAiSettings.MalSeasons && now - state.lastSeasonCheck >= (long)(seasonHours * 3600f) && now - state.lastCheck > 60)
            StartCoroutine(Extra(CheckSeasons(state.user)));
        else if (SusuAiSettings.MalWordOfDay && gemini && state.wordDay != Today && t.Hour >= wordFromHour && !QuietNow
                 && Time.unscaledTime >= wordRetryAt)
            StartCoroutine(Extra(WordOfTheDay(state.user)));
        else if (SusuAiSettings.MalWeekly && !QuietNow && t.Hour >= weeklyFromHour && WeeklyDue(t))
            StartCoroutine(Extra(Weekly(state.user)));
    }

    IEnumerator Extra(IEnumerator job)
    {
        extraBusy = true;
        try { yield return job; }
        finally { extraBusy = false; }
    }

    /// <summary>Waits for a one-off Gemini answer (null when it failed).</summary>
    static IEnumerator AskGemini(string prompt, string[] answer)
    {
        var chat = SusuChat.Instance;
        if (chat == null || !chat.HasKey) yield break;
        bool done = false;
        chat.Ask(prompt, chat.BuildSystemPrompt(null), true, a => { answer[0] = a; done = true; }, e => done = true);
        while (!done) yield return null;
    }

    static T ParseJson<T>(string text) where T : class
    {
        if (string.IsNullOrEmpty(text)) return null;
        text = text.Trim();
        if (text.StartsWith("```")) // a fenced block, in case the model adds one
        {
            int start = text.IndexOf('\n'), end = text.LastIndexOf("```", StringComparison.Ordinal);
            if (start > 0 && end > start) text = text.Substring(start + 1, end - start - 1);
        }
        try { return JsonUtility.FromJson<T>(text); }
        catch (Exception e) { Debug.LogWarning("[SusuAnime] Unexpected Gemini answer: " + e.Message); return null; }
    }

    static string Plain(string s) => string.IsNullOrWhiteSpace(s) ? "" : SusuTTS.StripAudioTags(s).Trim();

#pragma warning disable 0649 // filled by JsonUtility
    [Serializable] class NewsSummary { public string[] summaries; public string line; }
    [Serializable] class Word { public string word, reading, romaji, meaning, example, example_meaning, line; }

    [Serializable] class RelResponse { public RelData data; }
    [Serializable] class RelData { public RelPage Page; }
    [Serializable] class RelPage { public RelMedia[] media; }
    [Serializable] class RelMedia { public int idMal; public RelEdges relations; }
    [Serializable] class RelEdges { public RelEdge[] edges; }
    [Serializable] class RelEdge { public string relationType; public RelNode node; }
    [Serializable] class RelNode { public int idMal; public string type, format, status; public RelTitle title; public RelDate startDate; public RelCover coverImage; }
    [Serializable] class RelTitle { public string romaji, english, native; }
    [Serializable] class RelDate { public int year, month, day; }
    [Serializable] class RelCover { public string large; }
#pragma warning restore 0649

    // ---------- News summaries ----------

    static readonly Regex ArticleBlock = new Regex(@"<div class=""content clearfix"">(.*?)</div>", RegexOptions.Singleline | RegexOptions.Compiled);
    static readonly Regex Blank = new Regex(@"\s+", RegexOptions.Compiled);

    static string ArticleBody(string html)
    {
        var m = ArticleBlock.Match(html ?? "");
        return m.Success ? Blank.Replace(Clean(m.Groups[1].Value), " ").Trim() : "";
    }

    /// <summary>Reads each article and asks Gemini for one short summary per item and the line Susu says.</summary>
    IEnumerator SummarizeNews(string user, List<Notice> news)
    {
        pendingNewsLine = null;
        if (!SusuAiSettings.MalSummaries || SusuChat.Instance == null || !SusuChat.Instance.HasKey) yield break;

        var articles = new StringBuilder();
        for (int i = 0; i < news.Count; i++)
        {
            yield return new WaitForSecondsRealtime(requestGap);
            var r = new Reply();
            yield return Get(string.Format(ArticleUrl, news[i].newsId), r);
            if (user != state.user) yield break;
            string body = r.Ok ? ArticleBody(r.text) : "";
            articles.Append("\n\n[").Append(i + 1).Append("] Anime: ").Append(news[i].anime).Append("\nHeadline: ").Append(news[i].text);
            if (body.Length > 0) articles.Append("\nArticle: ").Append(body.Length > 2500 ? body.Substring(0, 2500) : body);
        }

        string prompt =
            "These anime news articles are about shows the user is watching:" + articles + "\n\n" +
            "Answer only with JSON: {\"summaries\": [one string per article, in the same order], \"line\": string}.\n" +
            $"- Each summary: 1 or 2 short sentences in {Lang} with what matters to a fan (new season, dates, delays, cast, " +
            "staff, trailers), in your own words; never copy sentences from the article.\n" +
            $"- \"line\": what you say out loud to tell the user about this news, at most 20 words, in {Lang}.";
        var answer = new string[1];
        yield return AskGemini(prompt, answer);
        if (user != state.user) yield break;

        var parsed = ParseJson<NewsSummary>(answer[0]);
        if (parsed?.summaries == null) yield break;
        for (int i = 0; i < news.Count && i < parsed.summaries.Length; i++) news[i].summary = Plain(parsed.summaries[i]);
        pendingNewsLine = string.IsNullOrWhiteSpace(parsed.line) ? null : parsed.line.Trim();
    }

    // ---------- Anime word of the day ----------

    IEnumerator WordOfTheDay(string user)
    {
        var top = state.entries.Take(12).ToList();
        var pool = top.Where(x => !state.wordAnime.Contains(x.id)).ToList();
        if (pool.Count == 0) pool = top;
        if (pool.Count == 0) yield break;
        var e = pool[UnityEngine.Random.Range(0, pool.Count)];

        string title = DisplayTitle(e) + (string.IsNullOrEmpty(e.titleNative) || e.titleNative == DisplayTitle(e) ? "" : " (" + e.titleNative + ")");
        string prompt =
            $"Teach the user one Japanese word or short expression connected to the anime \"{title}\": from its title, its " +
            "world, or something its characters or fans say. Pick something also useful in everyday Japanese and right for " +
            "the user's level.\n" +
            "Answer only with JSON: {\"word\": in Japanese script, \"reading\": in hiragana, \"romaji\": string, " +
            "\"meaning\": short English meaning, \"example\": one short natural Japanese sentence using it, " +
            "\"example_meaning\": its English meaning, " +
            $"\"line\": what you say out loud to introduce today's word and the anime it comes from, at most 25 words, in {Lang}}}.";
        var answer = new string[1];
        yield return AskGemini(prompt, answer);
        if (user != state.user) yield break;

        var w = ParseJson<Word>(answer[0]);
        if (w == null || string.IsNullOrWhiteSpace(w.word)) { wordRetryAt = Time.unscaledTime + 1800f; yield break; }

        state.wordDay = Today;
        state.wordAnime.Add(e.id);
        if (state.wordAnime.Count > 6) state.wordAnime.RemoveAt(0);
        state.word = $"{w.word} ({w.reading}, {w.romaji}) = {w.meaning}, from {DisplayTitle(e)}";

        var text = new StringBuilder("Anime word of the day - ").Append(DisplayTitle(e))
            .Append("\n").Append(w.word).Append(" (").Append(w.reading).Append(" / ").Append(w.romaji).Append("): ").Append(w.meaning);
        if (!string.IsNullOrWhiteSpace(w.example)) text.Append("\n").Append(w.example);
        if (!string.IsNullOrWhiteSpace(w.example_meaning)) text.Append("\n").Append(w.example_meaning);
        AddNotice(new Notice
        {
            time = Now, kind = Kind.Word, animeId = e.id, anime = DisplayTitle(e), url = SiteUrl + e.url, image = e.image,
            text = text.ToString(),
        });

        string line = !string.IsNullOrWhiteSpace(w.line) ? w.line.Trim()
            : InJapanese ? $"今日のアニメ単語は「{w.word}」だよ！" : $"Today's anime word is {w.romaji}, it means {w.meaning}!";
        Queue($"{w.word} ({w.reading}) - {w.meaning}", line, false);
    }

    // ---------- New seasons ----------

    IEnumerator CheckSeasons(string user)
    {
        long started = Now;
        state.lastSeasonCheck = started;
        Save();
        void RetryLater() { state.lastSeasonCheck = started - (long)(seasonHours * 3600f) + 3600; Save(); }

        // 1. Everything on the user's list, to know what they already have.
        var all = new List<MalItem>();
        bool fromApi = false;
        if (UseApi)
        {
            var res = new ListResult();
            yield return FetchApiList(null, all, res);
            if (user != state.user) yield break;
            fromApi = res.ok;
            if (!fromApi) all.Clear();
        }
        for (int offset = 0; !fromApi && offset <= 6000; offset += ListPage)
        {
            var r = new Reply();
            yield return Get(string.Format(AllListUrl, UnityWebRequest.EscapeURL(user), offset), r);
            if (user != state.user) yield break;
            MalItem[] page = r.Ok ? ParseList(r.text) : null;
            if (page == null) { Debug.LogWarning($"[SusuAnime] Season check: list failed ({r.code})."); RetryLater(); yield break; }
            all.AddRange(page);
            if (page.Length < ListPage) break;
            yield return new WaitForSecondsRealtime(requestGap);
        }
        var onList = new HashSet<int>(all.Select(i => i.anime_id));
        var parents = all.Where(i => i.status == 1 || i.status == 2).OrderByDescending(i => i.updated_at).Take(seasonParents).ToList();
        var parentTitle = new Dictionary<int, string>();
        foreach (var p in parents)
            parentTitle[p.anime_id] = !string.IsNullOrEmpty(Clean(p.anime_title_eng)) ? Clean(p.anime_title_eng) : Clean(p.anime_title);

        // 2. Their sequels on AniList.
        const string query = "query($ids:[Int]){Page(perPage:50){media(idMal_in:$ids,type:ANIME){idMal relations{edges{relationType " +
                             "node{idMal type format status title{romaji english native} startDate{year month day} coverImage{large}}}}}}}";
        var found = new Dictionary<int, Sequel>();
        for (int start = 0; start < parents.Count; start += 50)
        {
            yield return new WaitForSecondsRealtime(requestGap);
            string ids = string.Join(",", parents.Skip(start).Take(50).Select(p => p.anime_id));
            var r = new Reply();
            yield return Get(AniListUrl, r, "{\"query\":\"" + query + "\",\"variables\":{\"ids\":[" + ids + "]}}");
            if (user != state.user) yield break;
            RelResponse reply = null;
            if (r.Ok) try { reply = JsonUtility.FromJson<RelResponse>(r.text); } catch (Exception) { }
            var media = reply?.data?.Page?.media;
            if (media == null) { Debug.LogWarning($"[SusuAnime] Season check: AniList failed ({r.code}): {r.error}"); RetryLater(); yield break; }

            foreach (var m in media)
            {
                if (m.relations?.edges == null) continue;
                foreach (var edge in m.relations.edges)
                {
                    var n = edge?.node;
                    if (edge == null || edge.relationType != "SEQUEL" || n == null || n.type != "ANIME" || n.idMal <= 0) continue;
                    if (onList.Contains(n.idMal) || found.ContainsKey(n.idMal)) continue;
                    if (n.status != "NOT_YET_RELEASED" && n.status != "RELEASING") continue;
                    if (n.format != "TV" && n.format != "TV_SHORT" && n.format != "ONA" && n.format != "MOVIE") continue;
                    found[n.idMal] = new Sequel
                    {
                        id = n.idMal, parentId = m.idMal, format = n.format, status = n.status,
                        title = !string.IsNullOrEmpty(n.title?.english) ? n.title.english : n.title?.romaji ?? ("anime " + n.idMal),
                        titleNative = n.title?.native,
                        parentTitle = parentTitle.TryGetValue(m.idMal, out var pt) ? pt : "",
                        image = n.coverImage?.large,
                        year = n.startDate?.year ?? 0, month = n.startDate?.month ?? 0, day = n.startDate?.day ?? 0,
                    };
                }
            }
        }

        // 3. What changed since the last look (the very first look only learns what is there).
        bool report = state.seasonsKnown;
        var notices = new List<Notice>();
        foreach (var s in found.Values)
        {
            var old = state.sequels.Find(x => x.id == s.id);
            string sequelOf = string.IsNullOrEmpty(s.parentTitle) ? "" : $" (after {s.parentTitle})";
            if (old == null && report)
                notices.Add(SeasonNotice(s, $"New season announced: {s.title}{sequelOf}" + (s.year > 0 ? $" - starts {StartDate(s)}" : "")));
            else if (old != null && old.status == "NOT_YET_RELEASED" && s.status == "RELEASING" && report)
                notices.Add(SeasonNotice(s, $"{s.title} has started airing!{sequelOf}"));
        }
        state.sequels = found.Values.OrderBy(x => x.year == 0 ? 9999 : x.year).ThenBy(x => x.month).ThenBy(x => x.day).ToList();
        state.seasonsKnown = true;
        Save();
        Debug.Log($"[SusuAnime] Season check: {found.Count} upcoming or airing seasons of {parents.Count} anime, {notices.Count} new.");

        foreach (var n in notices) AddNotice(n);
        if (notices.Count == 1)
        {
            var s = found[notices[0].animeId];
            string name = SpokenSeasonTitle(s);
            Queue(notices[0].text, s.status == "RELEASING"
                ? (InJapanese ? $"{name}の新シーズンが始まったよ！" : $"Yay~ the new season of {name} has started!")
                : (InJapanese ? $"{name}の新シーズンが決まったよ！楽しみだね～" : $"Guess what? A new season of {name} was announced!"));
        }
        else if (notices.Count > 1)
            Queue($"{notices.Count} new seasons of your anime - see the chat",
                InJapanese ? $"新シーズンのお知らせが{notices.Count}つあるよ！" : $"Ooh, {notices.Count} of your anime have new seasons coming!");
    }

    Notice SeasonNotice(Sequel s, string text) => new Notice
    {
        time = Now, kind = Kind.Season, animeId = s.id, anime = s.title, url = SiteUrl + "/anime/" + s.id, image = s.image, text = text,
    };

    static string SpokenSeasonTitle(Sequel s)
    {
        string t = InJapanese && !string.IsNullOrEmpty(s.titleNative) ? s.titleNative : !string.IsNullOrEmpty(s.parentTitle) ? s.parentTitle : s.title;
        int colon = t.IndexOfAny(new[] { ':', '：' });
        return colon >= 3 ? t.Substring(0, colon).Trim() : t;
    }

    static string StartDate(Sequel s)
    {
        if (s.year <= 0) return "";
        if (s.month <= 0) return s.year.ToString();
        var d = new DateTime(s.year, s.month, Math.Max(1, s.day));
        return d.ToString(s.day > 0 ? "MMM d, yyyy" : "MMM yyyy", CultureInfo.InvariantCulture);
    }

    // ---------- Weekly summary ----------

    bool WeeklyDue(DateTime t)
    {
        long since = Now - state.weeklyAt;
        if (t.DayOfWeek == DayOfWeek.Sunday) return since > 2 * 86400;
        return state.weeklyAt > 0 && since >= 8 * 86400; // missed Sunday: catch up
    }

    IEnumerator Weekly(string user)
    {
        state.weeklyAt = Now;
        Save();

        long since = Now - 7 * 86400, now = Now;
        var recent = state.notices.Where(n => n.time >= since).ToList();
        var episodes = recent.Where(n => n.kind == Kind.Episode).ToList();
        var news = recent.Where(n => n.kind == Kind.News).ToList();
        var seasons = recent.Where(n => n.kind == Kind.Season).ToList();
        var waiting = state.entries.Where(e => e.airing && e.aired >= 0 && e.aired > e.watched).Take(6).ToList();
        var nextWeek = state.entries.Where(e => e.nextEp > 0 && e.nextAt > now && e.nextAt < now + 7 * 86400).OrderBy(e => e.nextAt).Take(8).ToList();
        var coming = state.sequels.Where(s => s.status == "NOT_YET_RELEASED").Take(5).ToList();
        if (episodes.Count + news.Count + seasons.Count + waiting.Count + nextWeek.Count + coming.Count == 0) yield break;

        var sb = new StringBuilder("Your anime week");
        if (episodes.Count > 0)
            sb.Append($"\n\nNew episodes ({episodes.Count}): ").Append(string.Join(", ",
                episodes.GroupBy(n => n.anime).Take(8).Select(g => g.Key + " ep " + string.Join("/", g.Select(n => n.episode).Where(x => x > 0)))));
        if (waiting.Count > 0)
            sb.Append("\nWaiting for you: ").Append(string.Join(", ", waiting.Select(e => $"{DisplayTitle(e)} ({e.aired - e.watched})")));
        if (news.Count > 0)
            sb.Append($"\nNews ({news.Count}): ").Append(string.Join(", ", news.Select(n => n.anime).Distinct().Take(6)));
        if (seasons.Count > 0)
            sb.Append("\nSeason news: ").Append(string.Join(", ", seasons.Select(n => n.anime).Distinct().Take(5)));
        if (coming.Count > 0)
            sb.Append("\nComing seasons: ").Append(string.Join(", ", coming.Select(s => s.title + (s.year > 0 ? $" ({StartDate(s)})" : ""))));
        if (nextWeek.Count > 0)
            sb.Append("\nNext week: ").Append(string.Join(", ", nextWeek.Select(e =>
                $"{DisplayTitle(e)} ep {e.nextEp} ({DateTimeOffset.FromUnixTimeSeconds(e.nextAt).ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture)})")));

        var cover = state.entries.FirstOrDefault(e => !string.IsNullOrEmpty(e.image));
        AddNotice(new Notice
        {
            time = Now, kind = Kind.Weekly, anime = "", text = sb.ToString(), image = cover?.image,
            url = SiteUrl + "/animelist/" + UnityWebRequest.EscapeURL(user) + "?status=1",
        });
        Queue("Your anime week is in the chat~", InJapanese
            ? $"今週のアニメまとめだよ！新しいエピソードは{episodes.Count}話、ニュースは{news.Count}件。チャットを見てね～"
            : $"Here's your anime week! {episodes.Count} new episodes and {news.Count} news. Take a look in the chat~", false);
    }
}
