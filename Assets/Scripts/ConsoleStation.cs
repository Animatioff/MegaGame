using UnityEngine;
using UnityEngine.Video;

[RequireComponent(typeof(VideoPlayer))]
public class ConsoleStation : MonoBehaviour
{
    [Header("Идентификация")]
    public string consoleTitle;
    public string gameTitle;

    [TextArea(4, 8)]
    public string description;

    [TextArea(5, 10)]
    public string facts;

    [Header("Камера при посадке")]
    public Transform seatCameraTarget;
    public Transform cameraLookTarget;

    [Header("Экран монитора (задел под эмулятор)")]
    public Renderer screenRenderer;
    public GameObject renderGameobject;

    [Header("Видео геймплея (attract mode)")]
    public VideoPlayer videoPlayer;
    public VideoClip gameplayVideo;
    public RenderTexture videoRenderTexture;
    public Material videoScreenMaterial;
    public Material idleScreenMaterial;
    public bool loopVideo = true;
    public bool muteVideo = true;

    private bool isOccupied;

    private void Reset()
    {
        videoPlayer = GetComponent<VideoPlayer>();
    }

    private void Awake()
    {
        if (videoPlayer == null)
            videoPlayer = GetComponent<VideoPlayer>();

        ConfigureVideoPlayer();
        SetOccupied(false);
    }

    private void ConfigureVideoPlayer()
    {
        videoPlayer.playOnAwake = false;
        videoPlayer.isLooping = loopVideo;
        videoPlayer.renderMode = VideoRenderMode.RenderTexture;

        if (gameplayVideo != null)
            videoPlayer.clip = gameplayVideo;

        if (videoRenderTexture != null)
            videoPlayer.targetTexture = videoRenderTexture;

        if (videoScreenMaterial != null && videoRenderTexture != null)
            videoScreenMaterial.mainTexture = videoRenderTexture;

        videoPlayer.audioOutputMode = muteVideo
            ? VideoAudioOutputMode.None
            : VideoAudioOutputMode.AudioSource;
    }

    public void SetOccupied(bool occupied)
    {
        isOccupied = occupied;

        if (isOccupied)
        {
            if (videoPlayer != null && videoPlayer.isPlaying)
                videoPlayer.Pause();

            if (screenRenderer != null && idleScreenMaterial != null)
                screenRenderer.sharedMaterial = idleScreenMaterial;
        }
        else
        {
            if (screenRenderer != null && videoScreenMaterial != null)
                screenRenderer.sharedMaterial = videoScreenMaterial;

            if (videoPlayer != null && gameplayVideo != null)
            {
                if (videoPlayer.clip != gameplayVideo)
                    videoPlayer.clip = gameplayVideo;

                if (videoRenderTexture != null && videoPlayer.targetTexture != videoRenderTexture)
                    videoPlayer.targetTexture = videoRenderTexture;

                if (!videoPlayer.isPlaying)
                    videoPlayer.Play();
            }
        }
    }
}