using UnityEngine;

public class MouseLook : MonoBehaviour
{
    public float mouseSensitivity = 2f;
    public Transform playerBody;
    public Transform cameraHolder;

    public bool CanLook { get; set; } = false;

    private float verticalRotation = 0f;

    public void SyncRotationFromCurrent()
    {
        if (cameraHolder == null || playerBody == null) return;

        float pitch = cameraHolder.localEulerAngles.x;
        if (pitch > 180f) pitch -= 360f;
        verticalRotation = Mathf.Clamp(pitch, -90f, 90f);

        playerBody.rotation = Quaternion.Euler(0f, playerBody.eulerAngles.y, 0f);
        cameraHolder.localRotation = Quaternion.Euler(verticalRotation, 0f, 0f);
    }

    void Update()
    {
        if (!CanLook || playerBody == null || cameraHolder == null) return;

        float mouseX = Input.GetAxis("Mouse X") * mouseSensitivity;
        float mouseY = Input.GetAxis("Mouse Y") * mouseSensitivity;

        playerBody.Rotate(Vector3.up * mouseX);

        verticalRotation -= mouseY;
        verticalRotation = Mathf.Clamp(verticalRotation, -90f, 90f);
        cameraHolder.localRotation = Quaternion.Euler(verticalRotation, 0f, 0f);
    }
}