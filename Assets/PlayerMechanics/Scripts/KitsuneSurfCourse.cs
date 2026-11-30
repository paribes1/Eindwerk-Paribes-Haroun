using System;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Eindwerk.PlayerMechanics
{
    /// <summary>Bewaart het checkpoint en zet de lokale speler terug na R of een val.</summary>
    // Laat deze Update na de spelerbesturing draaien zodat de controle de nieuwe positie gebruikt.
    [DefaultExecutionOrder(200)]
    public sealed class KitsuneSurfCourse : MonoBehaviour
    {
        // De editor vult deze lijsten bij het bouwen van de map.
        // Hetzelfde nummer in de vier lijsten hoort bij hetzelfde level: startplek, doelpositie, doelgrootte en valgrens.
        [SerializeField] private Transform[] stageStarts = Array.Empty<Transform>();
        [SerializeField] private Vector3[] goalCenters = Array.Empty<Vector3>();
        [SerializeField] private Vector3[] goalSizes = Array.Empty<Vector3>();
        [SerializeField] private float[] killHeights = Array.Empty<float>();

        // Het netwerk kan de lokale speler pas na het openen van de scene aanmaken.
        private const float PlayerSearchInterval = 0.15f;
        private CapsulePlayerController player;
        private Vector3 previousPosition;
        private float nextPlayerSearch;
        private int stage;
        private bool finished;

        public int StageCount => stageStarts.Length;
        // In de lijsten begint de telling bij 0. Voor de speler begint het parcours bij level 1.
        public int ActiveStage => stage;
        public bool Finished => finished;
        public bool HasLocalPlayer => player != null && player.HasLocalControl;

        /// <summary>Koppelt per deel de startplek, het doel en de valgrens aan de map.</summary>
        public void ConfigureCourse(Transform[] starts, Vector3[] centers, Vector3[] sizes, float[] floors)
        {
            stageStarts = starts;
            goalCenters = centers;
            goalSizes = sizes;
            killHeights = floors;
        }

        private void Start()
        {
            // Elk level heeft alle gegevens nodig. Zet het parcours uit als een lijst te kort of te lang is.
            if (StageCount == 0 || goalCenters.Length != StageCount || goalSizes.Length != StageCount
                || killHeights.Length != StageCount)
            {
                Debug.LogError("Surf checkpoints need a start, goal and fall height per stage.", this);
                enabled = false;
            }
        }

        private void RefreshLocalPlayer()
        {
            CapsulePlayerController candidate = null;
            foreach (CapsulePlayerController controller in FindObjectsByType<CapsulePlayerController>())
            {
                if (!controller.HasLocalControl)
                    continue;
                candidate = controller;
                break;
            }

            if (candidate == player)
                return;

            player = candidate;
            if (player == null)
                return;

            // Een nieuw lokaal personage begint aan het eerste level, ook na opnieuw verbinden.
            stage = 0;
            finished = false;
            player.ConfigureSurf();
            // Gebruik bij het verbinden eerst de startplek die de sessie heeft gekozen.
            player.SetSpawnPoint(player.transform.position, player.transform.rotation);
            previousPosition = player.transform.position;
        }

        private void Update()
        {
            if (Time.unscaledTime >= nextPlayerSearch)
            {
                nextPlayerSearch = Time.unscaledTime + PlayerSearchInterval;
                RefreshLocalPlayer();
            }
            if (!HasLocalPlayer || !player.gameObject.activeInHierarchy)
                return;

            // R verplaatst de speler direct. Tel die verplaatsing niet als een gepasseerd checkpoint.
            if (player.CursorCaptured && Keyboard.current != null && Keyboard.current.rKey.wasPressedThisFrame)
            {
                RetryStage();
                return;
            }
            // Onder de valgrens kun je de ramp niet meer bereiken. Zet de speler dan terug op de startplek van dit level.
            Vector3 position = player.transform.position;
            if (position.y < killHeights[stage])
            {
                RetryStage();
                return;
            }

            if (!finished && CrossedGoal(position))
            {
                if (stage == StageCount - 1)
                {
                    finished = true;
                }
                else
                {
                    stage++;
                    RetryStage();
                    return;
                }
            }

            previousPosition = position;
        }

        private bool CrossedGoal(Vector3 position)
        {
            // De doelzone is een onzichtbare doos rond het doelplatform.
            Bounds goal = new Bounds(goalCenters[stage], goalSizes[stage]);
            if (goal.Contains(position))
                return true;

            // Op hoge snelheid kan de speler tussen twee frames door de hele doelzone gaan.
            Vector3 movement = position - previousPosition;
            if (movement.sqrMagnitude <= 0.0001f)
                return false;

            // Volg de lijn tussen de vorige en huidige positie. Een snijpunt voorbij de huidige positie telt niet mee.
            var path = new Ray(previousPosition, movement.normalized);
            return goal.IntersectRay(path, out float distance) && distance <= movement.magnitude;
        }

        /// <summary>Zet de speler zonder snelheid terug bij het huidige checkpoint.</summary>
        public void RetryStage()
        {
            if (player == null)
                return;

            Transform checkpoint = stageStarts[stage];
            player.SetSpawnPoint(checkpoint.position, checkpoint.rotation);
            player.Warp(checkpoint.position, checkpoint.rotation);
            // Start de volgende controle aan het checkpoint. De verplaatsing terug naar de start mag niet als finish tellen.
            previousPosition = checkpoint.position;
        }
    }
}
