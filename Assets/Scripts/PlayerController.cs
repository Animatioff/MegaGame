using UnityEngine;

[RequireComponent(typeof(CharacterController))]
public class PlayerController : MonoBehaviour
{
    [Header("Движение")]
    public float walkSpeed = 3f;      // скорость ходьбы

    [Header("Гравитация")]
    public float gravity = -19.62f;   // ускорение падения

    private CharacterController controller;
    private Vector3 velocity;         // текущая вертикальная скорость

    void Start()
    {
        controller = GetComponent<CharacterController>();
    }

    void Update()
    {
        // Если стоим на земле — сбрасываем скорость падения,
        // чтобы капсула не «дрожала» и не накапливала скорость
        if (controller.isGrounded && velocity.y < 0f)
        {
            velocity.y = -2f;
        }

        // Читаем клавиши WASD / стрелки
        float x = Input.GetAxis("Horizontal"); // A, D
        float z = Input.GetAxis("Vertical");   // W, S

        // Направление относительно того, куда смотрит игрок
        Vector3 move = transform.right * x + transform.forward * z;

        // Если зажаты две клавиши (например, W+D) — не даём двигаться быстрее по диагонали
        if (move.magnitude > 1f) move.Normalize();

        // Двигаем контроллер
        controller.Move(move * walkSpeed * Time.deltaTime);

        // Применяем гравитацию, чтобы игрок не повисал в воздухе над ступеньками
        velocity.y += gravity * Time.deltaTime;
        controller.Move(velocity * Time.deltaTime);
    }
}
