using UnityEngine;

/// <summary>
/// Creates the MateSusu runtime object at startup:
/// chat client, Gemini model list, voice playback, voice lines, motions, the Voices / AI / MyAnimeList / Chat windows
/// and the MyAnimeList companion.
/// </summary>
public static class MateSusuBootstrap
{
    public static GameObject Root { get; private set; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Init()
    {
        if (Root != null) return;

        Root = new GameObject("MateSusu");
        Object.DontDestroyOnLoad(Root);

        // Always there: the key can be typed later in the AI window.
        Root.AddComponent<SusuChat>();
        Root.AddComponent<SusuGeminiModels>();

        Root.AddComponent<SusuTTS>();
        Root.AddComponent<SusuVoiceLines>();
        Root.AddComponent<SusuSystemAudio>();
        Root.AddComponent<SusuAutoTalk>();
        Root.AddComponent<SusuClipPlayer>();
        Root.AddComponent<SusuMotions>();
        Root.AddComponent<SusuIdleMotions>();
        Root.AddComponent<SusuSpeechBalloon>();
        Root.AddComponent<SusuChatMic>();
        Root.AddComponent<SusuVoicesMenu>();
        Root.AddComponent<SusuAiMenu>();
        Root.AddComponent<SusuAnimeMenu>();
        Root.AddComponent<SusuChatWindow>();
        Root.AddComponent<SusuModels>();
        Root.AddComponent<SusuMalAuth>();
        Root.AddComponent<SusuAnime>();
    }
}
