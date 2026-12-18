using System.Collections.Generic;
using UnityEngine;

namespace LunarRally
{
    /// <summary>
    /// «Лунный рейс»: станция осталась без связи. Нужно починить все ретрансляторы и вернуться
    /// на базу, пока не кончился кислород. Баллоны по пути и каждый починенный ретранслятор
    /// пополняют запас. Если кислород кончился — продолжаем с последнего ретранслятора
    /// со штрафом ко времени. В конце — время миссии и звёзды.
    /// </summary>
    [DefaultExecutionOrder(-50)]
    public class GameManager : MonoBehaviour
    {
        public enum State
        {
            Menu,
            Countdown,
            Playing,
            Paused,
            Failed,
            Victory
        }

        public struct Toast
        {
            public string Text;
            public Color Color;
            public float Time;
        }

        [Header("Ссылки")]
        [SerializeField] private GameInput input;
        [SerializeField] private RoverController rover;
        [SerializeField] private MoonTerrain terrain;
        [SerializeField] private MissionDirector mission;
        [SerializeField] private CanisterSpawner canisters;
        [SerializeField] private MeteorShower meteors;
        [SerializeField] private MotionCueing cueing;
        [SerializeField] private RoverCamera roverCamera;
        [SerializeField] private RoverAudio roverAudio;
        [SerializeField] private WheelForceFeedback forceFeedback;
        [SerializeField] private HapticVestController hapticVest;
        [SerializeField] private VrSessionManager vrSession;
        [SerializeField] private Transform spawnPoint;

        [Header("Мир")]
        [Tooltip("Ускорение свободного падения. Луна — 1.62; больше — меньше «парения» и мягче приземления")]
        [SerializeField] private float gravity = 5.5f;

        [Header("Старт")]
        [Tooltip("Обратный отсчёт: платформа оживает, пилот успевает приготовиться")]
        [SerializeField] private float countdownSeconds = 3f;

        [Header("Кислород, с")]
        [SerializeField] private float startOxygen = 120f;
        [SerializeField] private float maxOxygen = 150f;
        [SerializeField] private float relayOxygenBonus = 65f;
        [SerializeField] private float continueOxygen = 100f;
        [SerializeField] private float directHitPenalty = 10f;

        [Header("Метеориты")]
        [Tooltip("С какого починенного ретранслятора начинаются метеоритные дожди")]
        [SerializeField] private int meteorsFromRelay = 2;

        [Header("Время и звёзды")]
        [SerializeField] private float continuePenalty = 30f;
        [SerializeField] private float threeStarsTime = 690f;
        [SerializeField] private float twoStarsTime = 840f;

        public State CurrentState
        {
            get => _state;
            private set
            {
                _state = value;
                if (canisters != null) canisters.PickupsEnabled = value == State.Playing;
            }
        }

        public float Oxygen { get; private set; }
        public float MaxOxygen => maxOxygen;
        public float CountdownLeft { get; private set; }

        /// <summary>Чистое время езды.</summary>
        public float MissionTime { get; private set; }

        /// <summary>Штраф за продолжения после неудачи.</summary>
        public float PenaltyTime { get; private set; }

        public float TotalTime => MissionTime + PenaltyTime;
        public float ThreeStarsTime => threeStarsTime;
        public float TwoStarsTime => twoStarsTime;
        public float ContinuePenalty => continuePenalty;
        public float ContinueOxygen => continueOxygen;
        public float StartOxygen => startOxygen;
        public float BestTime { get; private set; }
        public int BestStars { get; private set; }
        public int Stars { get; private set; }
        public bool NewRecord { get; private set; }
        public int CanistersCollected { get; private set; }
        public int MeteorHits { get; private set; }
        public int Continues { get; private set; }
        public IReadOnlyList<Toast> Toasts => _toasts;

        public RoverController Rover => rover;
        public MissionDirector Mission => mission;
        public CanisterSpawner Canisters => canisters;
        public MeteorShower Meteors => meteors;
        public GameInput Controls => input;
        public HapticVestController HapticVest => hapticVest;

        private const string BestTimeKey = "LunarRally2DOF.Survey.BestTime";
        private const string BestStarsKey = "LunarRally2DOF.Survey.BestStars";

        private readonly List<Toast> _toasts = new();
        private State _state = State.Menu;
        private float _endTime;
        private float _lowOxygenBeep;
        private int _countdownShown;
        private bool _gasReleased;

        private void Awake()
        {
            Physics.gravity = new Vector3(0f, -gravity, 0f);
            BestTime = PlayerPrefs.GetFloat(BestTimeKey, 0f);
            BestStars = PlayerPrefs.GetInt(BestStarsKey, 0);

            // Без VSync на обычном мониторе игра выдаёт сотни кадров и греет GPU; в VR частотой управляет OpenXR.
            if (!UnityEngine.XR.XRSettings.isDeviceActive) QualitySettings.vSyncCount = 1;
        }

        private void OnEnable()
        {
            canisters.CanisterCollected += OnCanisterCollected;
            meteors.Impact += OnMeteorImpact;
            meteors.ShowerStarted += OnShowerStarted;
            mission.RelayRepaired += OnRelayRepaired;
            mission.Accomplished += OnAccomplished;
            rover.Landed += OnLanded;
        }

        private void OnDisable()
        {
            canisters.CanisterCollected -= OnCanisterCollected;
            meteors.Impact -= OnMeteorImpact;
            meteors.ShowerStarted -= OnShowerStarted;
            mission.RelayRepaired -= OnRelayRepaired;
            mission.Accomplished -= OnAccomplished;
            rover.Landed -= OnLanded;
            Time.timeScale = 1f;
        }

        private void Start()
        {
            EnterMenu();
        }

        // ================================================================ состояния

        public void EnterMenu()
        {
            Time.timeScale = 1f;
            CurrentState = State.Menu;
            rover.ControlsEnabled = false;
            meteors.Running = false;
            meteors.ResetSchedule();
            cueing.Parked = true;
            _gasReleased = false;
            _toasts.Clear();
            if (roverCamera != null) roverCamera.Showcase = true;

            mission.ResetMission();
            PlaceRover(spawnPoint.position, spawnPoint.rotation);
            canisters.ResetAll();
        }

        /// <summary>Новая миссия с начала.</summary>
        public void StartGame()
        {
            Oxygen = startOxygen;
            MissionTime = 0f;
            PenaltyTime = 0f;
            CanistersCollected = 0;
            MeteorHits = 0;
            Continues = 0;
            Stars = 0;
            NewRecord = false;

            mission.ResetMission();
            BeginCountdown(spawnPoint.position, spawnPoint.rotation);
        }

        /// <summary>Продолжить после неудачи с последнего починенного ретранслятора.</summary>
        public void ContinueMission()
        {
            Continues++;
            PenaltyTime += continuePenalty;
            Oxygen = continueOxygen;

            mission.GetCheckpoint(out var position, out var rotation);
            BeginCountdown(position, rotation);
            ShowToast($"Продолжаем. Штраф +{continuePenalty:0} с к времени", Warning);
        }

        private void BeginCountdown(Vector3 position, Quaternion rotation)
        {
            Time.timeScale = 1f;
            _toasts.Clear();
            if (roverCamera != null) roverCamera.Showcase = false;

            PlaceRover(position, rotation);
            if (vrSession != null && vrSession.IsVrActive) vrSession.RecenterHead();
            canisters.ResetAll();
            meteors.Running = false;
            meteors.ResetSchedule();
            rover.ControlsEnabled = false;
            rover.RefillBoost();

            // Платформа «оживает» ещё во время отсчёта — без рывка в момент старта.
            cueing.Parked = false;

            CountdownLeft = countdownSeconds;
            _countdownShown = int.MaxValue;
            CurrentState = State.Countdown;
            if (countdownSeconds <= 0f) BeginPlay();
        }

        private void BeginPlay()
        {
            CountdownLeft = 0f;
            rover.ControlsEnabled = true;
            CurrentState = State.Playing;
            roverAudio?.PlayCountdown(true);
            hapticVest?.PlayCountdown(true);
        }

        /// <summary>Поставить машину на колёса без падения: на старте пилот не должен получать толчок.</summary>
        private void PlaceRover(Vector3 position, Quaternion rotation)
        {
            if (terrain != null) position.y = terrain.WorldHeight(position) + 1.0f;
            rover.Teleport(position, rotation);
            if (roverCamera != null) roverCamera.SnapToTarget();
        }

        public void SetPaused(bool paused)
        {
            if (CurrentState != State.Playing && CurrentState != State.Paused) return;
            CurrentState = paused ? State.Paused : State.Playing;
            Time.timeScale = paused ? 0f : 1f;
            cueing.Parked = paused;
            rover.ControlsEnabled = !paused;
        }

        /// <summary>Выставить запас кислорода (автотест, отладка).</summary>
        public void SetOxygen(float seconds) => Oxygen = Mathf.Clamp(seconds, 0f, maxOxygen);

        private void EndMission(State result)
        {
            CurrentState = result;
            _endTime = Time.unscaledTime;
            _gasReleased = false;
            rover.ControlsEnabled = false;
            meteors.Running = false;
            cueing.Parked = true;
            if (roverCamera != null) roverCamera.Showcase = true;
        }

        // ================================================================ кадр

        private void Update()
        {
            if (input.CameraPressed && roverCamera != null && CurrentState != State.Menu)
            {
                roverCamera.Toggle();
                ShowToast(roverCamera.PreferredMode == RoverCamera.Mode.Cockpit ? "Вид из кабины" : "Вид сзади", Info);
            }

            switch (CurrentState)
            {
                case State.Menu:
                    if (input.QuitPressed) Quit();
                    else if (input.StartPressed || GasPressedAfterRelease()) StartGame();
                    break;

                case State.Countdown:
                    UpdateCountdown();
                    break;

                case State.Playing:
                    UpdatePlaying();
                    break;

                case State.Paused:
                    if (input.QuitPressed) Quit();
                    else if (input.MenuPressed) EnterMenu();
                    else if (input.PausePressed || input.StartPressed) SetPaused(false);
                    break;

                case State.Failed:
                    if (input.QuitPressed) Quit();
                    else if (input.MenuPressed) EnterMenu();
                    else if (Time.unscaledTime - _endTime > 2f && (input.StartPressed || GasPressedAfterRelease())) ContinueMission();
                    break;

                case State.Victory:
                    if (input.QuitPressed) Quit();
                    else if (Time.unscaledTime - _endTime > 3f && (input.StartPressed || input.MenuPressed || GasPressedAfterRelease())) EnterMenu();
                    break;
            }

            KeepInsideArena();

            for (var i = _toasts.Count - 1; i >= 0; i--)
            {
                if (Time.unscaledTime - _toasts[i].Time > 3.5f) _toasts.RemoveAt(i);
            }
        }

        /// <summary>
        /// «Газ в пол» как кнопка: срабатывает только после того, как педаль отпустили.
        /// Иначе зажатая педаль сама запускала бы игру и платформу.
        /// </summary>
        private bool GasPressedAfterRelease()
        {
            if (input.Throttle < 0.2f) _gasReleased = true;
            return _gasReleased && input.Throttle > 0.9f;
        }

        private void UpdateCountdown()
        {
            CountdownLeft -= Time.deltaTime;
            var shown = Mathf.CeilToInt(CountdownLeft);
            if (shown != _countdownShown && shown > 0)
            {
                _countdownShown = shown;
                roverAudio?.PlayCountdown(false);
                hapticVest?.PlayCountdown(false);
            }

            if (CountdownLeft <= 0f) BeginPlay();
        }

        private void UpdatePlaying()
        {
            if (input.PausePressed)
            {
                SetPaused(true);
                return;
            }

            if (input.ResetPressed) rover.ResetUpright();

            var dt = Time.deltaTime;
            MissionTime += dt;
            Oxygen -= dt;

            mission.Tick(dt);
            if (CurrentState != State.Playing) return;

            meteors.Running = mission.Completed >= meteorsFromRelay && !mission.ReturningHome;


            if (Oxygen < 20f)
            {
                _lowOxygenBeep -= dt;
                if (_lowOxygenBeep <= 0f)
                {
                    roverAudio?.PlayAlarm();
                    _lowOxygenBeep = 5f;
                }
            }

            if (Oxygen > 0f) return;

            Oxygen = 0f;
            EndMission(State.Failed);
            roverAudio?.PlayGameOver();
            hapticVest?.PlayFailed();
        }

        /// <summary>За кольцом гор грунта нет: не даём машине уехать за край и падать бесконечно.</summary>
        private void KeepInsideArena()
        {
            if (terrain == null) return;

            var origin = terrain.transform.position;
            var p = rover.transform.position;
            var flat = new Vector2(p.x - origin.x, p.z - origin.z);
            var limit = terrain.Size * 0.5f - 15f;
            if (flat.magnitude <= limit && p.y >= origin.y - 120f) return;

            var direction = flat.sqrMagnitude > 1f ? flat.normalized : Vector2.up;
            var back = direction * (terrain.PlayableRadius * 0.9f);
            var surface = terrain.SurfacePoint(origin.x + back.x, origin.z + back.y);
            rover.Teleport(surface + Vector3.up * 1.6f, Quaternion.LookRotation(new Vector3(-direction.x, 0f, -direction.y)));
            if (roverCamera != null) roverCamera.SnapToTarget();
            ShowToast("Край зоны миссии — возвращаем машину", Warning);
        }

        private static void Quit()
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
        }

        // ================================================================ события

        private void OnRelayRepaired(int completed)
        {
            Oxygen = Mathf.Min(maxOxygen, Oxygen + relayOxygenBonus);
            roverAudio?.PlayPickup(true);

            if (mission.ReturningHome)
            {
                ShowToast("Связь восстановлена! Возвращайся на базу", Success);
                return;
            }

            ShowToast($"Ретранслятор {completed} починен  ·  кислород +{relayOxygenBonus:0} с", Success);
            if (completed == meteorsFromRelay) ShowToast("Начинается метеоритная активность — следи за красными кольцами", Warning);
        }

        private void OnAccomplished()
        {
            Stars = TotalTime <= threeStarsTime ? 3 : TotalTime <= twoStarsTime ? 2 : 1;
            if (BestTime <= 0f || TotalTime < BestTime)
            {
                NewRecord = true;
                BestTime = TotalTime;
                PlayerPrefs.SetFloat(BestTimeKey, BestTime);
            }

            if (Stars > BestStars)
            {
                BestStars = Stars;
                PlayerPrefs.SetInt(BestStarsKey, BestStars);
            }

            PlayerPrefs.Save();
            EndMission(State.Victory);
            roverAudio?.PlayPickup(true);
        }

        private void OnCanisterCollected(OxygenCanister canister)
        {
            if (CurrentState != State.Playing) return;

            CanistersCollected++;
            Oxygen = Mathf.Min(maxOxygen, Oxygen + canister.OxygenBonus);
            ShowToast($"Кислород +{canister.OxygenBonus:0} с", Oxygen2);
            roverAudio?.PlayPickup(false);
        }

        private void OnLanded(float impactSpeed, float airTime)
        {
            roverAudio?.PlayThud(impactSpeed / 8f);
            roverCamera?.AddShake(Mathf.Clamp01(impactSpeed / 20f));
        }

        private void OnShowerStarted()
        {
            if (CurrentState != State.Playing) return;
            ShowToast("Метеоритный дождь! Объезжай красные кольца", Warning);
            roverAudio?.PlayAlarm();
        }

        private void OnMeteorImpact(Vector3 point, float strength, bool direct)
        {
            roverAudio?.PlayExplosion(strength);
            roverCamera?.AddShake(strength * 0.5f);
            cueing.AddShake(strength * 0.4f);

            var local = rover.transform.InverseTransformPoint(point);
            var side = local.x >= 0f ? -1f : 1f;
            cueing.AddKick(-Mathf.Sign(local.z) * 1.5f * strength, side * 2f * strength);
            forceFeedback?.SideImpact(side, strength);

            if (!direct || CurrentState != State.Playing) return;

            MeteorHits++;
            Oxygen = Mathf.Max(0f, Oxygen - directHitPenalty);
            ShowToast($"Попадание метеорита! Кислород −{directHitPenalty:0} с", Danger);
        }

        // ================================================================ сообщения

        private static readonly Color Info = new(0.85f, 0.92f, 1f);
        private static readonly Color Success = new(0.45f, 1f, 0.6f);
        private static readonly Color Oxygen2 = new(0.45f, 0.95f, 1f);
        private static readonly Color Warning = new(1f, 0.75f, 0.35f);
        private static readonly Color Danger = new(1f, 0.35f, 0.3f);

        public void ShowToast(string text, Color color)
        {
            _toasts.Add(new Toast { Text = text, Color = color, Time = Time.unscaledTime });
            if (_toasts.Count > 2) _toasts.RemoveAt(0);
        }

        public static string FormatTime(float seconds)
        {
            var s = Mathf.Max(0, Mathf.FloorToInt(seconds));
            return $"{s / 60:00}:{s % 60:00}";
        }
    }
}
