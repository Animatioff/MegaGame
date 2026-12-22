using UnityEngine;

public class ConsoleInteract : MonoBehaviour
{
    public ConsoleStation station;
    public GameFlowManager flowManager;
    public float interactDistance = 3f;
    public Transform player;

    void Update()
    {
        if (player == null || station == null || flowManager == null) return;

        float dist = Vector3.Distance(player.position, transform.position);
        if (dist <= interactDistance && Input.GetKeyDown(KeyCode.E))
        {
            flowManager.EnterConsole(station);
        }
    }
}