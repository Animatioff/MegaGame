using System.Collections.Generic;
using UnityEngine;

public class ConsoleInteract : MonoBehaviour
{
    [Header("Ссылки")]
    public ConsoleStation station;
    public GameFlowManager flowManager;
    public Transform player;

    [Header("Настройки взаимодействия")]
    public float interactDistance = 3f;
    public string promptFormat = "Нажмите E, чтобы запустить {0}";

    private static readonly List<ConsoleInteract> allStations = new List<ConsoleInteract>();
    private bool isShowingOwnPrompt = false;

    void OnEnable()
    {
        if (!allStations.Contains(this))
            allStations.Add(this);
    }

    void OnDisable()
    {
        allStations.Remove(this);
        if (isShowingOwnPrompt && flowManager != null)
        {
            flowManager.SetInteractPrompt(false);
            isShowingOwnPrompt = false;
        }
    }

    void Update()
    {
        if (player == null || station == null || flowManager == null) return;

        if (!flowManager.CanInteractWithConsoles)
        {
            if (isShowingOwnPrompt)
            {
                flowManager.SetInteractPrompt(false);
                isShowingOwnPrompt = false;
            }
            return;
        }

        ConsoleInteract closest = FindClosestInRange();
        bool isClosest = closest == this;

        if (isClosest)
        {
            string gameName = string.IsNullOrWhiteSpace(station.gameTitle)
                ? station.consoleTitle
                : station.gameTitle;

            flowManager.SetInteractPrompt(true, string.Format(promptFormat, gameName));
            isShowingOwnPrompt = true;

            if (Input.GetKeyDown(KeyCode.E))
            {
                flowManager.SetInteractPrompt(false);
                isShowingOwnPrompt = false;
                flowManager.EnterConsole(station);
            }
        }
        else if (isShowingOwnPrompt)
        {
            flowManager.SetInteractPrompt(false);
            isShowingOwnPrompt = false;
        }
    }

    private ConsoleInteract FindClosestInRange()
    {
        ConsoleInteract best = null;
        float bestDist = interactDistance;

        for (int i = 0; i < allStations.Count; i++)
        {
            ConsoleInteract candidate = allStations[i];
            if (candidate == null || !candidate.isActiveAndEnabled) continue;

            float dist = Vector3.Distance(player.position, candidate.transform.position);
            if (dist <= bestDist)
            {
                bestDist = dist;
                best = candidate;
            }
        }

        return best;
    }

    void OnDrawGizmosSelected()
    {
        Gizmos.color = Color.yellow;
        Gizmos.DrawWireSphere(transform.position, interactDistance);
    }
}