using System.Collections;
using UnityEngine;
using UnityEngine.UI;
using TMPro;

public class GameFlowManager : MonoBehaviour
{
    private enum GameState { MainMenu, Gameplay, PauseMenu, ConsoleView }
    private enum MusicTrack { None, Menu, Gameplay }

    [System.Serializable]
    public struct ShowcaseCameraPoint
    {
        public Transform point;
        public Transform lookAtTarget;
    }

    [Header("Игрок и камера")]
    public Transform mainCamera;
    public Transform playerCameraAnchor;
    public PlayerController playerController;
    public MouseLook mouseLook;

    [Header("Шоурум консолей")]
    public ShowcaseCameraPoint[] showcasePoints;
    public float viewDuration = 5f;
    public float fadeDuration = 0.7f;

    [Header("UI панели")]
    public CanvasGroup fadeOverlay;
    public GameObject mainMenuPanel;
    public GameObject pauseMenuPanel;
    public GameObject settingsPanel;
    public GameObject consoleHudPanel;

    [Header("Подсказка взаимодействия")]
    public GameObject interactPromptPanel;
    public TMP_Text interactPromptText;

    [Header("UI консоли")]
    public TMP_Text consoleTitleText;
    public TMP_Text consoleDescriptionText;
    public TMP_Text consoleFactsText;
    public Image exitHoldFillImage;
    public TMP_Text exitHoldLabel;
    public float holdEscToExitSeconds = 3f;

    [Header("Аудио и настройки")]
    public AudioSource menuMusicSource;
    public AudioSource gameplayMusicSource;
    public Slider musicVolumeSlider;
    public float musicCrossfadeDuration = 0.6f;

    private GameState currentState = GameState.MainMenu;
    private GameState stateBeforeSettings = GameState.MainMenu;
    private MusicTrack activeMusicTrack = MusicTrack.None;
    private ConsoleStation activeConsole;
    private Coroutine showcaseRoutine;
    private Coroutine transitionRoutine;
    private Coroutine musicRoutine;
    private float masterMusicVolume = 0.7f;
    private float escHoldTimer = 0f;
    private bool isTransitioning = false;

    private const string MusicVolumeKey = "RetroGames_MusicVolume";

    public bool CanInteractWithConsoles => !isTransitioning && currentState == GameState.Gameplay;

    void Start()
    {
        masterMusicVolume = PlayerPrefs.GetFloat(MusicVolumeKey, 0.7f);
        ApplyMusicVolumeImmediate(masterMusicVolume);

        if (musicVolumeSlider != null)
        {
            musicVolumeSlider.SetValueWithoutNotify(masterMusicVolume);
            musicVolumeSlider.onValueChanged.RemoveAllListeners();
            musicVolumeSlider.onValueChanged.AddListener(SetMusicVolume);
        }

        SetInteractPrompt(false);
        SetPanels(mainMenu: true, pause: false, settings: false, consoleHud: false);
        SetCursorLocked(false);
        SetPlayerControl(false);

        currentState = GameState.MainMenu;
        SwitchMusicForState(currentState, instant: true);
        showcaseRoutine = StartCoroutine(ShowcaseLoop());
    }

    void Update()
    {
        if (isTransitioning) return;

        switch (currentState)
        {
            case GameState.Gameplay:
                if (Input.GetKeyDown(KeyCode.Escape))
                {
                    OpenPauseMenu();
                }
                break;

            case GameState.PauseMenu:
                if (Input.GetKeyDown(KeyCode.Escape))
                {
                    if (settingsPanel != null && settingsPanel.activeSelf)
                        CloseSettings();
                    else
                        ResumeGameplay();
                }
                break;

            case GameState.ConsoleView:
                HandleConsoleExitHold();
                break;
        }
    }

    public void SetInteractPrompt(bool visible, string message = "")
    {
        if (interactPromptPanel != null)
        {
            interactPromptPanel.SetActive(visible);
        }

        if (visible && interactPromptText != null && !string.IsNullOrEmpty(message))
        {
            interactPromptText.text = message;
        }
    }

    public void OnStartGameClicked()
    {
        if (isTransitioning) return;
        if (showcaseRoutine != null) StopCoroutine(showcaseRoutine);
        if (transitionRoutine != null) StopCoroutine(transitionRoutine);
        transitionRoutine = StartCoroutine(TransitionToGameplay());
    }

    public void OpenSettings()
    {
        stateBeforeSettings = currentState;
        SetInteractPrompt(false);
        if (settingsPanel != null) settingsPanel.SetActive(true);
        if (mainMenuPanel != null) mainMenuPanel.SetActive(false);
        if (pauseMenuPanel != null) pauseMenuPanel.SetActive(false);
    }

    public void CloseSettings()
    {
        if (settingsPanel != null) settingsPanel.SetActive(false);
        if (mainMenuPanel != null) mainMenuPanel.SetActive(stateBeforeSettings == GameState.MainMenu);
        if (pauseMenuPanel != null) pauseMenuPanel.SetActive(stateBeforeSettings == GameState.PauseMenu);
    }

    public void QuitGame()
    {
        Application.Quit();
    }

    public void ResumeGameplay()
    {
        if (isTransitioning) return;
        currentState = GameState.Gameplay;
        SwitchMusicForState(currentState);
        SetPanels(false, false, false, false);
        SetCursorLocked(true);
        SetPlayerControl(true);
    }

    public void SetMusicVolume(float value)
    {
        masterMusicVolume = Mathf.Clamp01(value);
        PlayerPrefs.SetFloat(MusicVolumeKey, masterMusicVolume);

        if (musicRoutine == null)
        {
            ApplyMusicVolumeImmediate(masterMusicVolume);
        }
    }

    public void EnterConsole(ConsoleStation station)
    {
        if (isTransitioning || station == null) return;
        SetInteractPrompt(false);
        if (transitionRoutine != null) StopCoroutine(transitionRoutine);
        transitionRoutine = StartCoroutine(TransitionToConsole(station));
    }

    private void OpenPauseMenu()
    {
        currentState = GameState.PauseMenu;
        SwitchMusicForState(currentState);
        SetInteractPrompt(false);
        SetPlayerControl(false);
        SetCursorLocked(false);
        SetPanels(false, true, false, false);
    }

    private void SwitchMusicForState(GameState state, bool instant = false)
    {
        // Console mode: silence the whole game world. RetroArch is a separate process, so its sound is not affected.
        AudioListener.pause = state == GameState.ConsoleView;

        MusicTrack targetTrack = state == GameState.MainMenu
            ? MusicTrack.Menu
            : MusicTrack.Gameplay;

        if (targetTrack == activeMusicTrack && !instant)
            return;

        activeMusicTrack = targetTrack;

        AudioSource targetSource = targetTrack == MusicTrack.Menu ? menuMusicSource : gameplayMusicSource;
        AudioSource otherSource = targetTrack == MusicTrack.Menu ? gameplayMusicSource : menuMusicSource;

        if (targetSource == otherSource)
            otherSource = null;

        if (musicRoutine != null)
        {
            StopCoroutine(musicRoutine);
            musicRoutine = null;
        }

        if (instant || musicCrossfadeDuration <= 0.01f)
        {
            StopSource(otherSource);
            PlaySource(targetSource, masterMusicVolume);
        }
        else
        {
            musicRoutine = StartCoroutine(CrossfadeMusic(targetSource, otherSource));
        }
    }

    private void StopSource(AudioSource source)
    {
        if (source == null) return;
        source.volume = 0f;
        if (source.isPlaying) source.Stop();
    }

    private void PlaySource(AudioSource source, float volume)
    {
        if (source == null) return;
        source.volume = volume;
        if (!source.isPlaying) source.Play();
    }

    private IEnumerator CrossfadeMusic(AudioSource targetSource, AudioSource otherSource)
    {
        if (targetSource != null && !targetSource.isPlaying)
        {
            targetSource.volume = 0f;
            targetSource.Play();
        }

        float startOtherVol = otherSource != null ? otherSource.volume : 0f;
        float startTargetVol = targetSource != null ? targetSource.volume : 0f;
        float elapsed = 0f;

        while (elapsed < musicCrossfadeDuration)
        {
            elapsed += Time.deltaTime;
            float t = Mathf.Clamp01(elapsed / musicCrossfadeDuration);

            if (otherSource != null)
                otherSource.volume = Mathf.Lerp(startOtherVol, 0f, t);

            if (targetSource != null)
                targetSource.volume = Mathf.Lerp(startTargetVol, masterMusicVolume, t);

            yield return null;
        }

        StopSource(otherSource);

        if (targetSource != null)
            targetSource.volume = masterMusicVolume;

        musicRoutine = null;
    }

    private void ApplyMusicVolumeImmediate(float volume)
    {
        if (menuMusicSource != null)
            menuMusicSource.volume = activeMusicTrack == MusicTrack.Menu ? volume : 0f;

        if (gameplayMusicSource != null)
            gameplayMusicSource.volume = activeMusicTrack == MusicTrack.Gameplay ? volume : 0f;
    }

    private void HandleConsoleExitHold()
    {
        if (Input.GetKey(KeyCode.Escape))
        {
            escHoldTimer += Time.deltaTime;
            float progress = Mathf.Clamp01(escHoldTimer / holdEscToExitSeconds);
            UpdateExitHoldUI(progress, true);

            if (escHoldTimer >= holdEscToExitSeconds)
            {
                escHoldTimer = 0f;
                UpdateExitHoldUI(0f, false);
                if (transitionRoutine != null) StopCoroutine(transitionRoutine);
                transitionRoutine = StartCoroutine(TransitionToGameplay());
            }
        }
        else if (escHoldTimer > 0f)
        {
            escHoldTimer = Mathf.MoveTowards(escHoldTimer, 0f, Time.deltaTime * 2f);
            UpdateExitHoldUI(escHoldTimer / holdEscToExitSeconds, escHoldTimer > 0.01f);
        }
    }

    private void UpdateExitHoldUI(float progress, bool isHolding)
    {
        if (exitHoldFillImage != null) exitHoldFillImage.fillAmount = progress;
        if (exitHoldLabel != null)
        {
            float left = Mathf.Max(0f, holdEscToExitSeconds * (1f - progress));
            int secondsLeft = Mathf.CeilToInt(left);
            exitHoldLabel.text = isHolding
                ? $"Удерживайте Esc... {secondsLeft} с"
                : "Удерживайте Esc (3 с) для выхода";
        }
    }

    private IEnumerator ShowcaseLoop()
    {
        int index = 0;
        while (currentState == GameState.MainMenu && showcasePoints != null && showcasePoints.Length > 0)
        {
            ShowcaseCameraPoint entry = showcasePoints[index % showcasePoints.Length];
            if (entry.point != null && mainCamera != null)
            {
                mainCamera.SetParent(null);
                mainCamera.SetPositionAndRotation(entry.point.position, entry.point.rotation);

                if (entry.lookAtTarget != null)
                {
                    mainCamera.LookAt(entry.lookAtTarget.position);
                }
            }

            yield return Fade(0f);
            yield return new WaitForSeconds(viewDuration);
            yield return Fade(1f);

            index++;
        }
    }

    private IEnumerator TransitionToGameplay()
    {
        isTransitioning = true;
        SetInteractPrompt(false);
        yield return Fade(1f);

        if (activeConsole != null)
        {
            activeConsole.SetOccupied(false);
        }

        activeConsole = null;
        SetPanels(false, false, false, false);

        if (mainCamera != null && playerCameraAnchor != null)
        {
            mainCamera.SetParent(playerCameraAnchor, false);
            mainCamera.localPosition = Vector3.zero;
            mainCamera.localRotation = Quaternion.identity;
        }

        if (mouseLook != null) mouseLook.SyncRotationFromCurrent();

        currentState = GameState.Gameplay;
        SwitchMusicForState(currentState);
        SetPlayerControl(true);
        SetCursorLocked(true);

        yield return Fade(0f);
        isTransitioning = false;
    }

    private IEnumerator TransitionToConsole(ConsoleStation station)
    {
        isTransitioning = true;
        SetInteractPrompt(false);
        SetPlayerControl(false);
        SetCursorLocked(false);

        yield return Fade(1f);

        activeConsole = station;

        if (activeConsole.renderGameobject != null)
            activeConsole.renderGameobject.SetActive(true);

        activeConsole.SetOccupied(true);

        if (consoleTitleText != null) consoleTitleText.text = $"{station.consoleTitle} — {station.gameTitle}";
        if (consoleDescriptionText != null) consoleDescriptionText.text = station.description;
        if (consoleFactsText != null) consoleFactsText.text = station.facts;

        escHoldTimer = 0f;
        UpdateExitHoldUI(0f, false);

        if (mainCamera != null && station.seatCameraTarget != null)
        {
            mainCamera.SetParent(station.seatCameraTarget, false);
            mainCamera.localPosition = Vector3.zero;
            mainCamera.localRotation = Quaternion.identity;

            if (station.cameraLookTarget != null)
            {
                mainCamera.LookAt(station.cameraLookTarget.position);
            }
        }

        currentState = GameState.ConsoleView;
        SwitchMusicForState(currentState);
        SetPanels(false, false, false, true);

        yield return Fade(0f);
        isTransitioning = false;
    }

    private IEnumerator Fade(float targetAlpha)
    {
        if (fadeOverlay == null) yield break;

        float startAlpha = fadeOverlay.alpha;
        float elapsed = 0f;

        while (elapsed < fadeDuration)
        {
            elapsed += Time.deltaTime;
            fadeOverlay.alpha = Mathf.Lerp(startAlpha, targetAlpha, elapsed / fadeDuration);
            yield return null;
        }

        fadeOverlay.alpha = targetAlpha;
    }

    private void SetPanels(bool mainMenu, bool pause, bool settings, bool consoleHud)
    {
        if (mainMenuPanel != null) mainMenuPanel.SetActive(mainMenu);
        if (pauseMenuPanel != null) pauseMenuPanel.SetActive(pause);
        if (settingsPanel != null) settingsPanel.SetActive(settings);
        if (consoleHudPanel != null) consoleHudPanel.SetActive(consoleHud);
    }

    private void SetPlayerControl(bool enabled)
    {
        if (playerController != null) playerController.CanMove = enabled;
        if (mouseLook != null) mouseLook.CanLook = enabled;
    }

    private void SetCursorLocked(bool locked)
    {
        Cursor.lockState = locked ? CursorLockMode.Locked : CursorLockMode.None;
        Cursor.visible = !locked;
    }
}