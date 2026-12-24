using UnityEngine;
using UnityEngine.Video;

[RequireComponent(typeof(VideoPlayer))]
public class ConsoleStation : MonoBehaviour
{
    [Header("Информация о консоли")]
    public string consoleTitle;
    public string gameTitle;

    [TextArea(4, 8)]
    public string description;

    [TextArea(5, 10)]
    public string facts;

    [Header("Камера при посадке")]
    public Transform seatCameraTarget;
    public Transform cameraLookTarget;

    [Header("Экран эмулятора")]
    public Renderer screenRenderer;
    public GameObject renderGameobject;

    [Header("Видео в меню (attract mode)")]
    public VideoPlayer videoPlayer;
    public VideoClip gameplayVideo;
    public RenderTexture videoRenderTexture;
    public Material videoScreenMaterial;
    public Material idleScreenMaterial;
    public bool loopVideo = true;
    public bool muteVideo = true;

    private bool isOccupied;
    private RetroArchMuseumController retroArchController;

    private void Reset()
    {
        videoPlayer = GetComponent<VideoPlayer>();
    }

    private void Awake()
    {
        if (videoPlayer == null)
            videoPlayer = GetComponent<VideoPlayer>();

        retroArchController = FindRetroArchController();
        ConfigureVideoPlayer();
        SetOccupied(false);
    }

    private RetroArchMuseumController FindRetroArchController()
    {
        if (renderGameobject != null)
        {
            var controller = renderGameobject.GetComponent<RetroArchMuseumController>();
            if (controller != null) return controller;

            controller = renderGameobject.GetComponentInChildren<RetroArchMuseumController>(true);
            if (controller != null) return controller;
        }

        if (screenRenderer != null)
        {
            var controller = screenRenderer.GetComponent<RetroArchMuseumController>();
            if (controller != null) return controller;
        }

        return GetComponent<RetroArchMuseumController>();
    }

    private void ConfigureVideoPlayer()
    {
        if (videoPlayer == null) return;

        videoPlayer.enabled = true;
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
        if (retroArchController == null)
            retroArchController = FindRetroArchController();

        if (retroArchController != null)
        {
            if (isOccupied)
            {
                if (videoPlayer != null)
                {
                    videoPlayer.Stop();
                    videoPlayer.enabled = false;
                }

                if (screenRenderer != null && idleScreenMaterial != null)
                    screenRenderer.sharedMaterial = idleScreenMaterial;

                retroArchController.StartRendering();
            }
            else
            {
                retroArchController.StopRendering();

                if (screenRenderer != null && videoScreenMaterial != null)
                    screenRenderer.sharedMaterial = videoScreenMaterial;

                if (videoPlayer != null)
                {
                    videoPlayer.enabled = true;
                    if (gameplayVideo != null && videoPlayer.clip != gameplayVideo)
                        videoPlayer.clip = gameplayVideo;
                    if (videoRenderTexture != null && videoPlayer.targetTexture != videoRenderTexture)
                        videoPlayer.targetTexture = videoRenderTexture;
                    if (gameplayVideo != null && !videoPlayer.isPlaying)
                        videoPlayer.Play();
                }
            }

            return;
        }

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
