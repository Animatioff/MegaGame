using UnityEngine;

public class MouseLook : MonoBehaviour
{
    public float mouseSensitivity = 2f; // чувствительность мыши
    public Transform playerBody;        // сюда перетащите объект игрока (Capsule)

    private float verticalRotation = 0f; // накопленный наклон вверх/вниз

    void Start()
    {
        // ѕр€чем курсор и запираем его в центре экрана
        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = false;
    }

    void Update()
    {
        // ƒвижение мыши с прошлого кадра
        float mouseX = Input.GetAxis("Mouse X") * mouseSensitivity;
        float mouseY = Input.GetAxis("Mouse Y") * mouseSensitivity;

        // √оризонталь: крутим тело игрока вокруг вертикальной оси
        playerBody.Rotate(Vector3.up * mouseX);

        // ¬ертикаль: накапливаем угол и зажимаем его,
        // чтобы нельз€ было крутить камеру через спину
        verticalRotation -= mouseY;
        verticalRotation = Mathf.Clamp(verticalRotation, -90f, 90f);

        // ѕримен€ем наклон к камере (скрипт висит на камере)
        transform.localRotation = Quaternion.Euler(verticalRotation, 0f, 0f);
    }
}
