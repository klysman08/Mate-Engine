using System;
using System.Collections;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

/// <summary>
/// Logs in to MyAnimeList (OAuth 2 with PKCE, the flow MyAnimeList's API asks of apps that cannot keep a secret).
/// With a login Susu reads private lists through the official API and can update the list (mark episodes watched).
///
/// The login opens MyAnimeList in the browser; after the user allows MateSusu, MyAnimeList sends the browser back
/// to a page this app serves on localhost for a moment (<see cref="RedirectUri"/>), which hands over the code.
/// Tokens are stored encrypted for the current Windows user (DPAPI, see <see cref="SusuAiSettings.Protect"/>)
/// and refreshed before they expire (they last about a month).
///
/// Needs a MyAnimeList API Client ID: create one at https://myanimelist.net/apiconfig (App Type "other",
/// App Redirect URL = <see cref="RedirectUri"/>), then put it in <see cref="BuiltInClientId"/> or in .env as
/// MAL_CLIENT_ID. A Client ID is not a secret.
/// </summary>
public class SusuMalAuth : MonoBehaviour
{
    public static SusuMalAuth Instance { get; private set; }

    /// <summary>MateSusu's MyAnimeList API Client ID (public). .env MAL_CLIENT_ID overrides it.</summary>
    public const string BuiltInClientId = "abcafa8699763dcbdc356a09206f48bc";

    public const int Port = 53917;
    public const string RedirectUri = "http://localhost:53917/matesusu/mal/";
    public const string ApiRoot = "https://api.myanimelist.net/v2";
    const string AuthorizeUrl = "https://myanimelist.net/v1/oauth2/authorize";
    const string TokenUrl = "https://myanimelist.net/v1/oauth2/token";
    const string TokenPref = "MateSusu.MAL.Tokens";
    const float LoginTimeout = 300f;

    public static string ClientId => (MateSusuEnv.Get("MAL_CLIENT_ID", BuiltInClientId) ?? "").Trim();
    static string ClientSecret => (MateSusuEnv.Get("MAL_CLIENT_SECRET", "") ?? "").Trim(); // only for "web" type apps

    /// <summary>Raised when the login state or the status line changes.</summary>
    public event Action Changed;

    [Serializable] class Tokens { public string access, refresh, user; public long expiresAt; }

    Tokens tokens;
    HttpListener listener;
    string verifier, expectedState, status = "";
    readonly object gate = new object();
    string gotCode, gotState, gotError; // set by the listener thread
    bool waiting, exchanging;
    float waitUntil;

    public bool LoggedIn => tokens != null && !string.IsNullOrEmpty(tokens.refresh);
    /// <summary>The MyAnimeList user name of the login ("" when logged out).</summary>
    public string UserName => LoggedIn ? tokens.user ?? "" : "";
    public bool Busy => waiting || exchanging;

    /// <summary>One line for the AI window.</summary>
    public string Status
    {
        get
        {
            if (ClientId.Length == 0) return "Logging in needs a MyAnimeList API Client ID (see README).";
            if (waiting) return "Waiting for you in the browser... allow MateSusu there.";
            if (exchanging) return "Logging in...";
            if (LoggedIn) return "Logged in as " + UserName + ": private list and marking episodes as watched.";
            return string.IsNullOrEmpty(status) ? "Not logged in: the list must be public, and Susu cannot update it." : status;
        }
    }

    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(this); return; }
        Instance = this;
        try
        {
            string json = SusuAiSettings.Unprotect(PlayerPrefs.GetString(TokenPref, ""));
            if (json.Length > 0) tokens = JsonUtility.FromJson<Tokens>(json);
        }
        catch (Exception) { tokens = null; }
    }

    void OnDestroy()
    {
        StopListener();
        if (Instance == this) Instance = null;
    }

    // ---------- Login ----------

    public void Login()
    {
        if (Busy) return;
        if (ClientId.Length == 0) { SetStatus(Status); return; }

        StopListener();
        verifier = RandomString(96);   // PKCE "plain": the challenge is the verifier itself (all MyAnimeList supports)
        expectedState = RandomString(32);
        lock (gate) { gotCode = gotState = gotError = null; }
        try
        {
            listener = new HttpListener();
            // Any path on the port, on both loopback addresses (Mono binds "localhost" to [::1] only): the browser
            // comes back to whatever redirect URL the app has on MyAnimeList, as long as it uses this port.
            listener.Prefixes.Add("http://localhost:" + Port + "/");
            listener.Prefixes.Add("http://127.0.0.1:" + Port + "/");
            listener.Start();
            listener.BeginGetContext(OnRequest, listener);
        }
        catch (Exception e)
        {
            StopListener();
            SetStatus($"Could not open the sign-in return page on port {Port}: {e.Message}");
            return;
        }

        waiting = true;
        waitUntil = Time.unscaledTime + LoginTimeout;
        Changed?.Invoke();
        Application.OpenURL(AuthorizeUrl + "?response_type=code" +
            "&client_id=" + Uri.EscapeDataString(ClientId) +
            "&code_challenge=" + verifier + "&code_challenge_method=plain" +
            "&state=" + expectedState);
        // No redirect_uri: MyAnimeList then uses the app's registered one, and rejects the whole request
        // (invalid_client) when a given one differs from it even slightly.
    }

    public void Logout()
    {
        CancelLogin();
        tokens = null;
        PlayerPrefs.DeleteKey(TokenPref);
        PlayerPrefs.Save();
        SetStatus("Logged out.");
        Debug.Log("[SusuMAL] Logged out.");
    }

    public void CancelLogin()
    {
        waiting = false;
        StopListener();
        Changed?.Invoke();
    }

    /// <summary>Runs on a thread-pool thread: takes the browser's return, answers it with a short page.</summary>
    void OnRequest(IAsyncResult result)
    {
        var l = (HttpListener)result.AsyncState;
        HttpListenerContext ctx;
        try { ctx = l.EndGetContext(result); }
        catch (Exception) { return; } // stopped

        var q = ctx.Request.QueryString;
        bool ours = q["code"] != null || q["error"] != null;
        string page = ours
            ? (q["error"] != null
                ? "<h2>MateSusu</h2><p>MyAnimeList did not log you in (" + WebUtility.HtmlEncode(q["error"]) + "). You can close this tab.</p>"
                : "<h2>MateSusu</h2><p>Done! You can close this tab and go back to Susu.</p>")
            : "<p>MateSusu</p>";
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes("<!doctype html><html><head><meta charset=\"utf-8\"><title>MateSusu</title></head>" +
                "<body style=\"font-family:sans-serif;text-align:center;margin-top:15vh\">" + page + "</body></html>");
            ctx.Response.StatusCode = ours ? 200 : 404;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = bytes.Length;
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
            ctx.Response.OutputStream.Close();
        }
        catch (Exception) { }

        if (ours)
            lock (gate) { gotCode = q["code"]; gotState = q["state"]; gotError = q["error"]; }
        else
            try { l.BeginGetContext(OnRequest, l); } catch (Exception) { } // e.g. /favicon.ico: keep waiting
    }

    void Update()
    {
        if (!waiting) return;
        string code, state, error;
        lock (gate) { code = gotCode; state = gotState; error = gotError; }

        if (code == null && error == null)
        {
            if (Time.unscaledTime > waitUntil) { CancelLogin(); SetStatus("The login timed out. Try again."); }
            return;
        }
        waiting = false;
        StopListener();
        if (error != null) { SetStatus("MyAnimeList did not log you in (" + error + ")."); return; }
        if (state != expectedState) { SetStatus("The login answer did not match. Try again."); return; }
        StartCoroutine(Exchange(code));
    }

    IEnumerator Exchange(string code)
    {
        exchanging = true;
        Changed?.Invoke();
        try
        {
            var form = "client_id=" + Uri.EscapeDataString(ClientId) +
                       (ClientSecret.Length > 0 ? "&client_secret=" + Uri.EscapeDataString(ClientSecret) : "") +
                       "&grant_type=authorization_code&code=" + Uri.EscapeDataString(code) +
                       "&code_verifier=" + verifier;
            var got = new TokenReply();
            yield return PostToken(form, got);
            if (got.token == null) { SetStatus("Login failed: " + got.error); yield break; }
            tokens = new Tokens { access = got.token.access_token, refresh = got.token.refresh_token, expiresAt = Now + got.token.expires_in };

            var me = new ApiReply();
            yield return Send("GET", ApiRoot + "/users/@me", null, me);
            UserInfo info = null;
            if (me.Ok) try { info = JsonUtility.FromJson<UserInfo>(me.text); } catch (Exception) { }
            if (info == null || string.IsNullOrEmpty(info.name)) { tokens = null; SetStatus("Login failed: could not read your MyAnimeList user."); yield break; }

            tokens.user = info.name;
            SaveTokens();
            Debug.Log("[SusuMAL] Logged in as " + info.name + ".");
            SusuAiSettings.MalProfile = "https://myanimelist.net/profile/" + info.name; // follow the account that logged in
            SetStatus("");
        }
        finally
        {
            exchanging = false;
            Changed?.Invoke();
        }
    }

    // ---------- API ----------

    public class ApiReply
    {
        public string text, error;
        public long code;
        public bool Ok => code >= 200 && code < 300 && text != null;
    }

    /// <summary>Calls the MyAnimeList API with the login (refreshing the token when needed, and once more after a 401).
    /// form = application/x-www-form-urlencoded body for PATCH/POST/PUT.</summary>
    public IEnumerator Send(string method, string url, string form, ApiReply into)
    {
        if (!LoggedIn) { into.code = 401; into.error = "not logged in"; yield break; }
        if (tokens.expiresAt - Now < 86400) yield return Refresh();

        for (int attempt = 0; attempt < 2 && LoggedIn; attempt++)
        {
            using (var req = new UnityWebRequest(url, method) { downloadHandler = new DownloadHandlerBuffer(), timeout = 30 })
            {
                if (form != null)
                {
                    req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(form));
                    req.SetRequestHeader("Content-Type", "application/x-www-form-urlencoded");
                }
                req.SetRequestHeader("Authorization", "Bearer " + tokens.access);
                yield return req.SendWebRequest();
                into.code = req.responseCode;
                into.text = req.downloadHandler.text;
                into.error = req.result == UnityWebRequest.Result.Success ? null : req.error + " " + Short(into.text);
            }
            if (into.code != 401 || attempt > 0) yield break;
            yield return Refresh(); // the access token was refused: refresh and try once more
        }
    }

    IEnumerator Refresh()
    {
        if (tokens == null) yield break;
        var form = "client_id=" + Uri.EscapeDataString(ClientId) +
                   (ClientSecret.Length > 0 ? "&client_secret=" + Uri.EscapeDataString(ClientSecret) : "") +
                   "&grant_type=refresh_token&refresh_token=" + Uri.EscapeDataString(tokens.refresh);
        var got = new TokenReply();
        yield return PostToken(form, got);
        if (got.token == null)
        {
            if (got.code == 400 || got.code == 401) // the refresh token is no longer valid
            {
                Debug.LogWarning("[SusuMAL] The login expired: " + got.error);
                tokens = null;
                PlayerPrefs.DeleteKey(TokenPref);
                SetStatus("The MyAnimeList login expired. Log in again.");
            }
            yield break;
        }
        tokens.access = got.token.access_token;
        if (!string.IsNullOrEmpty(got.token.refresh_token)) tokens.refresh = got.token.refresh_token;
        tokens.expiresAt = Now + got.token.expires_in;
        SaveTokens();
    }

    class TokenReply { public TokenJson token; public string error; public long code; }

    static IEnumerator PostToken(string form, TokenReply into)
    {
        using (var req = new UnityWebRequest(TokenUrl, UnityWebRequest.kHttpVerbPOST)
        {
            uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(form)),
            downloadHandler = new DownloadHandlerBuffer(),
            timeout = 30
        })
        {
            req.SetRequestHeader("Content-Type", "application/x-www-form-urlencoded");
            yield return req.SendWebRequest();
            into.code = req.responseCode;
            string text = req.downloadHandler.text;
            if (req.result == UnityWebRequest.Result.Success)
                try { into.token = JsonUtility.FromJson<TokenJson>(text); } catch (Exception) { }
            if (into.token == null || string.IsNullOrEmpty(into.token.access_token))
            {
                into.token = null;
                into.error = $"({req.responseCode}) {Short(text)}";
            }
        }
    }

#pragma warning disable 0649 // filled by JsonUtility
    [Serializable] class TokenJson { public string access_token, refresh_token, token_type; public long expires_in; }
    [Serializable] class UserInfo { public int id; public string name; }
#pragma warning restore 0649

    // ---------- Helpers ----------

    void SaveTokens()
    {
        string sealedText = SusuAiSettings.Protect(JsonUtility.ToJson(tokens));
        if (sealedText.Length == 0) { Debug.LogWarning("[SusuMAL] Could not encrypt the login, so it is kept for this session only."); return; }
        PlayerPrefs.SetString(TokenPref, sealedText);
        PlayerPrefs.Save();
    }

    void SetStatus(string s)
    {
        status = s;
        Changed?.Invoke();
    }

    void StopListener()
    {
        if (listener == null) return;
        try { listener.Stop(); listener.Close(); } catch (Exception) { }
        listener = null;
    }

    const string Unreserved = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~";

    static string RandomString(int length)
    {
        var bytes = new byte[length];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
        var sb = new StringBuilder(length);
        foreach (byte b in bytes) sb.Append(Unreserved[b % Unreserved.Length]);
        return sb.ToString();
    }

    static string Short(string s) => string.IsNullOrEmpty(s) ? "" : s.Length > 200 ? s.Substring(0, 200) : s;
}
