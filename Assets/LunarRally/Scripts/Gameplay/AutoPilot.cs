using UnityEngine;

namespace LunarRally
{
    /// <summary>
    /// Автопилот: проходит миссию сам — едет к текущей цели, останавливается в кольце
    /// для ремонта, при нехватке кислорода заезжает за ближайшим баллоном, объезжает застревания.
    /// Нужен, чтобы проверить платформу без пилота (F9), и для автотеста.
    /// Как только человек сдвигает руль или педали — автопилот отключается.
    /// </summary>
    [DefaultExecutionOrder(-200)]
    public class AutoPilot : MonoBehaviour
    {
        [SerializeField] private GameManager game;
        [SerializeField] private GameInput input;
        [SerializeField] private RoverController rover;
        [SerializeField] private bool engaged;

        [Tooltip("Отключаться, когда человек трогает управление")]
        [SerializeField] private bool yieldToHuman = true;

        [Tooltip("При каком запасе кислорода сворачивать за баллоном, с")]
        [SerializeField] private float oxygenDetour = 55f;

        public bool Engaged
        {
            get => engaged;
            set
            {
                engaged = value;
                _engagedAt = Time.unscaledTime;
                if (!engaged) input.ClearOverride();
            }
        }

        /// <summary>Нажимать ли «старт» на экранах меню и неудачи (автотест миссии).</summary>
        public bool AutoStart { get; set; } = true;

        private float _stuckTimer;
        private float _reverseTimer;
        private float _reverseSteer;
        private float _nextStartPress;
        private float _engagedAt;
        private Vector3 _humanBaseline;

        private void Update()
        {
            if (input.AutopilotTogglePressed)
            {
                Engaged = !Engaged;
                game.ShowToast(Engaged ? "Автопилот включён (F9 — выключить)" : "Автопилот выключен", Color.white);
            }

            if (!engaged) return;

            // Отдаём управление, когда человек СДВИНУЛ руль или педаль относительно того, как они
            // стояли при включении: неотцентрованный руль или лежащая на педали нога не в счёт.
            if (yieldToHuman)
            {
                var human = input.HumanInput;
                if (Time.unscaledTime - _engagedAt < 0.5f)
                {
                    _humanBaseline = human;
                }
                else if (Mathf.Abs(human.x - _humanBaseline.x) > 0.3f || Mathf.Abs(human.y - _humanBaseline.y) > 0.3f
                         || Mathf.Abs(human.z - _humanBaseline.z) > 0.3f)
                {
                    Engaged = false;
                    game.ShowToast("Автопилот выключен — управление у пилота", Color.white);
                    return;
                }
            }

            var state = game.CurrentState;
            if (state == GameManager.State.Menu || state == GameManager.State.Failed)
            {
                input.SetOverride(0f, 0f, 0f, false);
                if (AutoStart && Time.unscaledTime >= _nextStartPress)
                {
                    _nextStartPress = Time.unscaledTime + 1f;
                    input.PressStart();
                }

                return;
            }

            if (state != GameManager.State.Playing)
            {
                input.SetOverride(0f, 0f, 0f, false);
                return;
            }

            Drive(Time.deltaTime);
        }

        private void Drive(float dt)
        {
            var mission = game.Mission;
            var position = rover.transform.position;

            // В кольце ремонта — остановиться и ждать.
            if (mission.InZone && !mission.ReturningHome)
            {
                var braking = rover.ForwardSpeed > 1f ? 1f : 0f;
                input.SetOverride(0f, 0f, braking, false);
                _stuckTimer = 0f;
                return;
            }

            var target = mission.TargetPosition;
            var stopAtTarget = !mission.ReturningHome;

            if (game.Oxygen < oxygenDetour)
            {
                var canister = game.Canisters.Nearest(position);
                if (canister != null && Vector3.Distance(canister.transform.position, position) < 160f)
                {
                    target = canister.transform.position;
                    stopAtTarget = false;
                }
            }

            // Застряли — сдаём назад с вывернутыми колёсами.
            if (_reverseTimer > 0f)
            {
                _reverseTimer -= dt;
                input.SetOverride(_reverseSteer, 0f, 1f, false);
                return;
            }

            if (rover.IsGrounded && rover.Speed < 1.2f) _stuckTimer += dt;
            else _stuckTimer = 0f;

            if (_stuckTimer > 2.5f)
            {
                _stuckTimer = 0f;
                _reverseTimer = 1.6f;
                _reverseSteer = Random.value > 0.5f ? 1f : -1f;
                return;
            }

            var local = rover.transform.InverseTransformPoint(target);
            var distance = new Vector2(local.x, local.z).magnitude;
            var angle = Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg;
            var steer = Mathf.Clamp(angle / 28f, -1f, 1f);
            var throttle = Mathf.Abs(angle) > 70f ? 0.55f : 1f;
            var brake = 0f;

            // Подъезжаем к ретранслятору плавно, чтобы остановиться в кольце.
            if (stopAtTarget && distance < 55f)
            {
                var wanted = Mathf.Lerp(2f, 15.5f, Mathf.InverseLerp(6f, 55f, distance));
                if (rover.ForwardSpeed > wanted + 1f)
                {
                    throttle = 0f;
                    brake = 0.75f;
                }
                else if (rover.ForwardSpeed > wanted)
                {
                    throttle = 0f;
                }
            }

            var boost = Mathf.Abs(angle) < 15f && rover.IsGrounded && rover.BoostEnergy > 0.6f && distance > 120f;
            input.SetOverride(steer, throttle, brake, boost);
        }
    }
}
