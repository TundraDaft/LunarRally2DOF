using System;
using UnityEngine;

namespace LunarRally
{
    /// <summary>
    /// Миссия «Лунный рейс»: по очереди починить все ретрансляторы (остановиться в кольце
    /// на несколько секунд) и вернуться на базу. Хранит прогресс и контрольную точку
    /// для продолжения после неудачи.
    /// </summary>
    public class MissionDirector : MonoBehaviour
    {
        [SerializeField] private RoverController rover;
        [SerializeField] private RelayStation[] relays = Array.Empty<RelayStation>();
        [SerializeField] private Transform basePad;

        [Header("Ремонт")]
        [SerializeField] private float zoneRadius = 9f;
        [SerializeField] private float repairTime = 3f;
        [Tooltip("Чинить можно только почти остановившись, м/с")]
        [SerializeField] private float maxRepairSpeed = 3f;

        [Header("Возвращение")]
        [SerializeField] private float baseRadius = 14f;

        public event Action<int> RelayRepaired;
        public event Action Accomplished;

        public int Total => relays.Length;
        public int Completed { get; private set; }
        public bool ReturningHome => Completed >= relays.Length;
        public bool Finished { get; private set; }
        public float RepairProgress { get; private set; }
        public bool InZone { get; private set; }
        public bool TooFastToRepair { get; private set; }
        public float ZoneRadius => ReturningHome ? baseRadius : zoneRadius;
        public float MaxRepairSpeed => maxRepairSpeed;
        public Vector3 BasePosition => basePad.position;

        public Vector3 TargetPosition => ReturningHome ? basePad.position : relays[Completed].transform.position;

        public string TargetLabel => ReturningHome ? "ВЕРНИСЬ НА БАЗУ" : $"РЕТРАНСЛЯТОР {Completed + 1} / {Total}";

        public float DistanceToTarget
        {
            get
            {
                var d = TargetPosition - rover.transform.position;
                d.y = 0f;
                return d.magnitude;
            }
        }

        /// <summary>Длина маршрута база → все ретрансляторы → база, по прямой, м.</summary>
        public float RouteLength
        {
            get
            {
                var length = 0f;
                var previous = basePad.position;
                foreach (var r in relays)
                {
                    length += Flat(r.transform.position - previous);
                    previous = r.transform.position;
                }

                return length + Flat(basePad.position - previous);
            }
        }

        private void Awake()
        {
            foreach (var r in relays) r.SetZoneRadius(zoneRadius);
        }

        public void ResetMission() => SetCompleted(0);

        /// <summary>Выставить прогресс (продолжение после неудачи, автотест).</summary>
        public void SetCompleted(int count)
        {
            Completed = Mathf.Clamp(count, 0, relays.Length);
            Finished = false;
            RepairProgress = 0f;
            InZone = false;
            for (var i = 0; i < relays.Length; i++)
            {
                relays[i].SetState(i < Completed ? RelayStation.State.Repaired
                    : i == Completed ? RelayStation.State.Target
                    : RelayStation.State.Dormant);
            }
        }

        /// <summary>Где продолжить после неудачи: рядом с последним починенным ретранслятором (или на базе), носом к цели.</summary>
        public void GetCheckpoint(out Vector3 position, out Quaternion rotation)
        {
            var from = Completed == 0 ? basePad.position : relays[Completed - 1].transform.position;
            var to = TargetPosition;
            var direction = to - from;
            direction.y = 0f;
            if (direction.sqrMagnitude < 1f) direction = Vector3.forward;
            direction.Normalize();

            position = from + direction * (zoneRadius + 6f);
            rotation = Quaternion.LookRotation(direction, Vector3.up);
        }

        public void Tick(float dt)
        {
            if (Finished) return;

            InZone = DistanceToTarget < ZoneRadius;

            if (ReturningHome)
            {
                TooFastToRepair = false;
                if (!InZone) return;

                Finished = true;
                Accomplished?.Invoke();
                return;
            }

            TooFastToRepair = InZone && rover.Speed > maxRepairSpeed;
            if (InZone && !TooFastToRepair) RepairProgress += dt / repairTime;
            else if (!InZone) RepairProgress = Mathf.MoveTowards(RepairProgress, 0f, dt);

            var relay = relays[Completed];
            relay.SetProgress(RepairProgress);
            if (RepairProgress < 1f) return;

            relay.SetState(RelayStation.State.Repaired);
            Completed++;
            RepairProgress = 0f;
            InZone = false;
            if (!ReturningHome) relays[Completed].SetState(RelayStation.State.Target);
            RelayRepaired?.Invoke(Completed);
        }

        private static float Flat(Vector3 v)
        {
            v.y = 0f;
            return v.magnitude;
        }
    }
}
