using UnityEngine;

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
}
