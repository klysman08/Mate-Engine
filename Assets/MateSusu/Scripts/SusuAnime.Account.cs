using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using UnityEngine;

/// <summary>
/// The MyAnimeList companion with a login (<see cref="SusuMalAuth"/>):
/// - lists are read through the official API, so private lists work;
/// - episodes can be marked as watched: with the button on a new-episode notice, or by telling Susu in the chat
///   ("I just watched episode 5 of Frieren"). Susu ends her reply with a marker the app turns into the update;
///   every update shows a notice with an UNDO button.
/// </summary>
public partial class SusuAnime
{
    /// <summary>True when the lists come from the API: logged in as the user being followed.</summary>
    bool UseApi
    {
        get
        {
            var auth = SusuMalAuth.Instance;
            return auth != null && auth.LoggedIn && string.Equals(auth.UserName, state.user, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>True when Susu may update the list being followed (the chat prompt tells her how).</summary>
    public bool CanUpdateList => UseApi;

    bool? usedApi;

    /// <summary>Logging in re-reads the list right away (the private one, through the API).</summary>
    void WatchLogin()
    {
        bool now = UseApi;
        if (usedApi == null) { usedApi = now; return; }
        if (usedApi == now) return;
        usedApi = now;
        StatusChanged?.Invoke();
        if (now && !checking) StartCoroutine(Check());
    }

    // ---------- Reading lists through the API ----------

#pragma warning disable 0649 // filled by JsonUtility
    [Serializable] class ApiList { public ApiEntry[] data; public ApiPaging paging; }
    [Serializable] class ApiEntry { public ApiNode node; public ApiListStatus list_status; }
    [Serializable] class ApiNode { public int id, num_episodes; public string title, status; public ApiPicture main_picture; public ApiAlt alternative_titles; }
    [Serializable] class ApiPicture { public string medium, large; }
    [Serializable] class ApiAlt { public string en, ja; }
    [Serializable] class ApiListStatus { public string status, updated_at; public int num_episodes_watched; }
    [Serializable] class ApiPaging { public string next; }
    [Serializable] class ApiMyStatus { public string status; public int num_episodes_watched; }
#pragma warning restore 0649

    const string ApiFields = "list_status,num_episodes,status,alternative_titles,main_picture";

    class ListResult { public bool ok; public long code; public string error; }

    /// <summary>The user's list from the API, as the same items load.json gives. status: "watching", or null for all.</summary>
    IEnumerator FetchApiList(string status, List<MalItem> into, ListResult result)
    {
        string url = SusuMalAuth.ApiRoot + "/users/@me/animelist?fields=" + ApiFields + "&limit=1000&nsfw=true" +
                     (status != null ? "&status=" + status : "");
        for (int page = 0; page < 20 && url != null; page++)
        {
            var r = new SusuMalAuth.ApiReply();
            yield return SusuMalAuth.Instance.Send("GET", url, null, r);
            if (!r.Ok) { result.code = r.code; result.error = r.error; yield break; }
            ApiList list = null;
            try { list = JsonUtility.FromJson<ApiList>(r.text); } catch (Exception) { }
            if (list?.data == null) { result.error = "unexpected answer"; yield break; }
            foreach (var d in list.data)
                if (d?.node != null && d.node.id > 0) into.Add(ToItem(d));
            url = string.IsNullOrEmpty(list.paging?.next) ? null : list.paging.next;
            if (url != null) yield return new WaitForSecondsRealtime(requestGap);
        }
        result.ok = true;
    }

    static MalItem ToItem(ApiEntry d)
    {
        long updated = 0;
        if (DateTimeOffset.TryParse(d.list_status?.updated_at ?? "", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when))
            updated = when.ToUnixTimeSeconds();
        return new MalItem
        {
            anime_id = d.node.id,
            anime_title = d.node.title,
            anime_title_eng = d.node.alternative_titles?.en,
            anime_num_episodes = d.node.num_episodes,
            anime_airing_status = d.node.status == "currently_airing" ? 1 : d.node.status == "finished_airing" ? 2 : 3,
            anime_url = "/anime/" + d.node.id,
            anime_image_path = d.node.main_picture?.medium,
            num_watched_episodes = d.list_status?.num_episodes_watched ?? 0,
            updated_at = updated,
            status = ListStatusCode(d.list_status?.status),
        };
    }

    static int ListStatusCode(string s)
    {
        switch (s)
        {
            case "watching": return 1;
            case "completed": return 2;
            case "on_hold": return 3;
            case "dropped": return 4;
            case "plan_to_watch": return 6;
            default: return 0;
        }
    }

    // ---------- Marking episodes as watched ----------

    /// <summary>Sets how many episodes of an anime the user has watched on MyAnimeList (completed at the last one).
    /// done(ok, message) runs on the main thread.</summary>
    public void SetWatched(int animeId, int episodes, Action<bool, string> done, string restoreStatus = null)
    {
        if (!UseApi) { done?.Invoke(false, "Log in to MyAnimeList in the MyAnimeList window (radial menu) so Susu can update your list."); return; }
        StartCoroutine(SetWatchedRoutine(animeId, episodes, done, restoreStatus));
    }

    IEnumerator SetWatchedRoutine(int animeId, int episodes, Action<bool, string> done, string restoreStatus)
    {
        var e = state.entries.Find(x => x.id == animeId);
        string status = restoreStatus ?? (e != null && e.total > 0 && episodes >= e.total ? "completed" : "watching");
        var r = new SusuMalAuth.ApiReply();
        yield return SusuMalAuth.Instance.Send("PATCH", SusuMalAuth.ApiRoot + "/anime/" + animeId + "/my_list_status",
            "num_watched_episodes=" + Mathf.Max(0, episodes) + "&status=" + status, r);
        if (!r.Ok)
        {
            Debug.LogWarning($"[SusuAnime] Could not update {animeId} ({r.code}): {r.error}");
            done?.Invoke(false, "MyAnimeList did not accept the change (" + r.code + ").");
            yield break;
        }
        ApiMyStatus now = null;
        try { now = JsonUtility.FromJson<ApiMyStatus>(r.text); } catch (Exception) { }
        if (e != null)
        {
            e.watched = now != null ? now.num_episodes_watched : episodes;
            Save();
        }
        Debug.Log($"[SusuAnime] {animeId}: {episodes} episodes watched ({status}).");
        done?.Invoke(true, status == "completed" ? "completed" : "");
    }

    /// <summary>Marks an episode watched and shows it in the chat with an UNDO button (the chat's own request,
    /// or the button on a new-episode notice when handle is given).</summary>
    public void MarkWatched(int animeId, int episodes, SusuChatWindow.NoticeHandle handle = null)
    {
        var e = state.entries.Find(x => x.id == animeId);
        if (e == null) return;
        int before = e.watched;
        string title = DisplayTitle(e);
        handle?.SetAction("SAVING...", null);
        SetWatched(animeId, episodes, (ok, info) =>
        {
            string text = ok
                ? (info == "completed" ? $"Marked {title} as completed on MyAnimeList ({episodes} episodes)." : $"Marked episode {episodes} of {title} as watched on MyAnimeList.")
                : info;
            var h = handle;
            if (h == null && SusuChatWindow.Instance != null) h = SusuChatWindow.Instance.AddNotice(text, SiteUrl + e.url, e.image);
            else h?.SetText(h.Text + "\n" + text);
            if (h == null) return;
            if (!ok) { if (handle != null) h.SetAction($"MARK EP {episodes} WATCHED", x => MarkWatched(animeId, episodes, x)); else h.SetAction(null, null); return; }
            h.SetAction("UNDO", x =>
            {
                x.SetAction("UNDOING...", null);
                SetWatched(animeId, before, (ok2, _) =>
                {
                    x.SetText(x.Text + "\n" + (ok2 ? $"Undone: back to {before} episodes watched." : "Could not undo it on MyAnimeList."));
                    x.SetAction(ok2 ? null : "UNDO", ok2 ? null : (Action<SusuChatWindow.NoticeHandle>)(y => MarkWatched(animeId, before, y)));
                }, "watching");
            });
        });
    }

    // Susu's marker in a chat reply: {{watched:ANIME_ID:EPISODES}}. A marker still being streamed is hidden too.
    static readonly Regex WatchedMarker = new Regex(@"\{\{\s*watched\s*:\s*(\d+)\s*:\s*(\d+)\s*\}\}", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex PartialMarker = new Regex(@"\{\{[^}]*\}?$", RegexOptions.Compiled);

    /// <summary>Removes list markers from a reply (for the bubble and the voice).</summary>
    public static string StripMarkers(string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf("{{", StringComparison.Ordinal) < 0) return text;
        return PartialMarker.Replace(WatchedMarker.Replace(text, ""), "").Trim();
    }

    /// <summary>Carries out the list markers in Susu's reply (only for anime on the Watching list, sensible
    /// episode numbers, and while logged in).</summary>
    public void ApplyMarkers(string reply)
    {
        if (string.IsNullOrEmpty(reply) || !UseApi) return;
        var done = new HashSet<int>();
        foreach (Match m in WatchedMarker.Matches(reply))
        {
            if (!int.TryParse(m.Groups[1].Value, out int id) || !int.TryParse(m.Groups[2].Value, out int eps)) continue;
            var e = state.entries.Find(x => x.id == id);
            if (e == null || !done.Add(id) || eps < 1) continue;
            if (e.total > 0 && eps > e.total) eps = e.total;
            if (eps == e.watched) continue;
            MarkWatched(id, eps);
        }
    }

    /// <summary>What the chat prompt says about updating the list (only while logged in).</summary>
    const string ListRule =
        "You can update their MyAnimeList list. When the user clearly says they watched episodes of an anime in the list " +
        "above (for example \"I just watched episode 5 of X\" or \"I'm caught up with X\"), end your reply with " +
        "{{watched:ID:N}}, where ID is the anime's id from the list and N the total number of episodes they have now " +
        "watched. Only when they say so clearly; never for plans or guesses. The app removes the marker and confirms on screen.";
}
