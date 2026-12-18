using System;
using System.Collections.Generic;
using BHaptics;
using UnityEngine;

namespace LunarRally
{
    /// <summary>
    /// Тактильная обратная связь для виброжилета bHaptics TactSuit (X40 / X16).
    /// Синтезирует послойный паттерн для 20 передних и 20 задних моторов (сетка 4×5 на каждой стороне)
    /// по физике лунохода и событиям миссии и отправляет в локальный bHaptics Player по WebSocket.
    /// Работает без внешних DLL и облачных API-ключей; при отсутствии bHaptics Player игра не тормозит и не падает.
    /// </summary>
    [DefaultExecutionOrder(210)]
    public class HapticVestController : MonoBehaviour
    {
        internal const int TestPort = 42666;
        public const int Rows = 5;
        public const int Cols = 4;
        public const int MotorsPerSide = 20;

        private const string AppId = "MechatronicsVR.LunarRally2DOF";
        private const string AppName = "Lunar_Rally_2DOF";
        private const float SendInterval = 0.05f;
        private const int FrameDurationMillis = 110;

        private enum CueKind
        {
            TestWave,
            Countdown,
            Landed,
            Crash,
            MeteorBlast,
            MeteorDirect,
            ShowerWarning,
            RelayRepaired,
            CanisterPickup,
            Victory,
            Failed
        }

        private struct ActiveCue
        {
            public CueKind Kind;
            public float Elapsed;
            public float Duration;
            public float Strength;
            public Vector3 LocalDir;
            public bool Go;
            public bool ClearOnPause;
        }

        [Header("Ссылки")]
        [SerializeField] private RoverController rover;
        [SerializeField] private GameManager game;
        [SerializeField] private MissionDirector mission;
        [SerializeField] private CanisterSpawner canisters;
        [SerializeField] private MeteorShower meteors;
        [SerializeField] private MotionCueing cueing;

        [Header("Подключение bHaptics Player")]
        [SerializeField] private bool vestEnabled = true;
        [SerializeField] private string host = "127.0.0.1";
        [SerializeField] private int port = 15881;
        [Tooltip("Отзеркалить левую и правую стороны сетки 4×5")]
        [SerializeField] private bool mirrorLeftRight;

        [Header("Общая сила")]
        [Range(0f, 1.5f)] public float intensity = 0.85f;

        [Header("Сила эффектов")]
        [SerializeField, Range(0f, 1.5f)] private float rumbleGain = 0.30f;
        [SerializeField, Range(0f, 1.5f)] private float boostGain = 0.62f;
        [SerializeField, Range(0f, 1.5f)] private float gForceGain = 0.24f;
        [SerializeField, Range(0f, 1.5f)] private float landingGain = 0.85f;
        [SerializeField, Range(0f, 1.5f)] private float crashGain = 0.95f;
        [SerializeField, Range(0f, 1.5f)] private float meteorGain = 1.0f;
        [SerializeField, Range(0f, 1.5f)] private float repairGain = 0.50f;
        [SerializeField, Range(0f, 1.5f)] private float pickupGain = 0.55f;
        [SerializeField, Range(0f, 1.5f)] private float oxygenPulseGain = 0.65f;

        public bool VestEnabled
        {
            get => vestEnabled;
            set
            {
                if (vestEnabled == value) return;
                vestEnabled = value;
                if (!value) StopAllImmediate();
            }
        }

        public float Intensity
        {
            get => intensity;
            set => intensity = Mathf.Clamp(value, 0f, 1.5f);
        }

        public bool PlayerConnected => _client != null && _client.IsConnected;
        public bool VestPaired => _client != null && _client.VestPaired;
        public int ConnectedDeviceCount => _client != null ? _client.ConnectedDeviceCount : 0;
        public long FramesSent => _client != null ? _client.FramesSent : 0;
        public long TurnOffsSent => _client != null ? _client.TurnOffsSent : 0;
        public bool TestWaveActive => _testWaveRemaining > 0f;
        public int PeakMotorLevel { get; private set; }
        public string ActiveCuesSummary { get; private set; } = "";
        public int[] FrontMotors => _frontOut;
        public int[] BackMotors => _backOut;

        public string Status
        {
            get
            {
                if (!vestEnabled) return "выключен";
                if (PlayerConnected && VestPaired) return "TactSuit подключён";
                if (PlayerConnected) return "bHaptics Player (жилет не сопряжён)";
                return $"ожидание bHaptics Player ({host}:{ActivePort})";
            }
        }

        private int ActivePort => MotionPlatformBridge.TestRun ? TestPort : port;

        private readonly float[] _front = new float[MotorsPerSide];
        private readonly float[] _back = new float[MotorsPerSide];
        private readonly int[] _frontOut = new int[MotorsPerSide];
        private readonly int[] _backOut = new int[MotorsPerSide];
        private readonly List<ActiveCue> _cues = new();
        private readonly List<string> _cueLabels = new();

        private BHapticsVestClient _client;
        private bool _shutdown = true;
        private bool _wasActive;
        private bool _urgentFlush;
        private float _nextSendTime;
        private float _testWaveRemaining;
        private float _heartbeatPhase;
        private Vector3 _smoothedAccel;
        private GameManager.State _prevState = GameManager.State.Menu;

        private void OnEnable()
        {
            _shutdown = false;
            StartClient();

            if (rover != null)
            {
                rover.Landed += OnLanded;
                rover.CrashedAt += OnCrashedAt;
            }

            if (meteors != null)
            {
                meteors.Impact += OnMeteorImpact;
                meteors.ShowerStarted += OnShowerStarted;
            }

            if (mission != null)
            {
                mission.RelayRepaired += OnRelayRepaired;
                mission.Accomplished += OnAccomplished;
            }

            if (canisters != null)
            {
                canisters.CanisterCollected += OnCanisterCollected;
            }
        }

        private void OnDisable()
        {
            if (rover != null)
            {
                rover.Landed -= OnLanded;
                rover.CrashedAt -= OnCrashedAt;
            }

            if (meteors != null)
            {
                meteors.Impact -= OnMeteorImpact;
                meteors.ShowerStarted -= OnShowerStarted;
            }

            if (mission != null)
            {
                mission.RelayRepaired -= OnRelayRepaired;
                mission.Accomplished -= OnAccomplished;
            }

            if (canisters != null)
            {
                canisters.CanisterCollected -= OnCanisterCollected;
            }

            ShutdownClient();
        }

        private void OnApplicationQuit() => ShutdownClient();

        private void StartClient()
        {
            if (_client != null) return;
            var reconnectMs = MotionPlatformBridge.TestRun ? 200 : 2500;
            _client = new BHapticsVestClient(host, ActivePort, AppId, AppName, reconnectMs);
            _client.Start();
        }

        private void ShutdownClient()
        {
            if (_shutdown) return;
            _shutdown = true;

            ClearOutputState();

            if (_client != null)
            {
                _client.Shutdown();
                _client = null;
            }
        }

        // =====================================================================  Публичные триггеры

        /// <summary>Диагностическая волна: 0..0.9 с по груди сверху вниз, 0.9..1.8 с по спине сверху вниз.</summary>
        public void TriggerTestWave()
        {
            if (!vestEnabled || (cueing != null && cueing.EmergencyHold)) return;

            for (var i = _cues.Count - 1; i >= 0; i--)
            {
                if (_cues[i].Kind == CueKind.TestWave) _cues.RemoveAt(i);
            }

            _testWaveRemaining = 1.8f;
            AddCue(new ActiveCue
            {
                Kind = CueKind.TestWave,
                Duration = 1.8f,
                Strength = 0.85f,
                ClearOnPause = false
            });
        }

        public void PlayCountdown(bool go)
        {
            if (!vestEnabled) return;
            AddCue(new ActiveCue
            {
                Kind = CueKind.Countdown,
                Duration = go ? 0.28f : 0.14f,
                Strength = go ? 0.72f : 0.40f,
                Go = go,
                ClearOnPause = false
            });
        }

        public void PlayFailed()
        {
            if (!vestEnabled) return;
            AddCue(new ActiveCue
            {
                Kind = CueKind.Failed,
                Duration = 0.60f,
                Strength = 0.75f,
                ClearOnPause = false
            });
        }

        /// <summary>Мгновенно погасить все активные эффекты и моторы жилета.</summary>
        public void StopAllImmediate()
        {
            _cues.Clear();
            _testWaveRemaining = 0f;
            ClearOutputState();
            _client?.TurnOffAll();
        }

        private void ClearOutputState()
        {
            Array.Clear(_front, 0, MotorsPerSide);
            Array.Clear(_back, 0, MotorsPerSide);
            Array.Clear(_frontOut, 0, MotorsPerSide);
            Array.Clear(_backOut, 0, MotorsPerSide);
            PeakMotorLevel = 0;
            ActiveCuesSummary = "";
            _wasActive = false;
            _urgentFlush = false;
        }

        // =====================================================================  Обработчики событий

        private void OnLanded(float impactSpeed, float airTime)
        {
            if (!IsPlayingState()) return;
            var strength = Mathf.Clamp01(impactSpeed / 10f) * landingGain;
            if (strength < 0.05f) return;

            AddCue(new ActiveCue
            {
                Kind = CueKind.Landed,
                Duration = 0.32f,
                Strength = strength,
                ClearOnPause = true
            });
        }

        private void OnCrashedAt(Vector3 localDir, float impact)
        {
            if (!IsPlayingState()) return;
            var strength = Mathf.Clamp01(impact / 15f) * crashGain;
            if (strength < 0.05f) return;

            AddCue(new ActiveCue
            {
                Kind = CueKind.Crash,
                Duration = 0.35f,
                Strength = strength,
                LocalDir = localDir,
                ClearOnPause = true
            });
        }

        private void OnMeteorImpact(Vector3 point, float strength, bool direct)
        {
            if (!IsPlayingState() || rover == null) return;
            var scaled = Mathf.Clamp01(strength) * meteorGain;
            if (scaled < 0.04f) return;

            var local = rover.transform.InverseTransformPoint(point);
            local.y = 0f;
            var dir = local.sqrMagnitude > 0.0001f ? local.normalized : Vector3.forward;

            AddCue(new ActiveCue
            {
                Kind = direct ? CueKind.MeteorDirect : CueKind.MeteorBlast,
                Duration = direct ? 0.75f : 0.45f,
                Strength = direct ? Mathf.Max(scaled, 0.85f * meteorGain) : scaled * 0.75f,
                LocalDir = dir,
                ClearOnPause = true
            });
        }

        private void OnShowerStarted()
        {
            if (!IsPlayingState()) return;
            AddCue(new ActiveCue
            {
                Kind = CueKind.ShowerWarning,
                Duration = 0.30f,
                Strength = 0.45f,
                ClearOnPause = true
            });
        }

        private void OnRelayRepaired(int completed)
        {
            if (!IsPlayingState()) return;
            AddCue(new ActiveCue
            {
                Kind = CueKind.RelayRepaired,
                Duration = 0.55f,
                Strength = 0.75f,
                ClearOnPause = true
            });
        }

        private void OnAccomplished()
        {
            AddCue(new ActiveCue
            {
                Kind = CueKind.Victory,
                Duration = 1.1f,
                Strength = 0.85f,
                ClearOnPause = false
            });
        }

        private void OnCanisterCollected(OxygenCanister canister)
        {
            if (!IsPlayingState()) return;
            AddCue(new ActiveCue
            {
                Kind = CueKind.CanisterPickup,
                Duration = 0.40f,
                Strength = pickupGain,
                ClearOnPause = true
            });
        }

        private bool IsPlayingState() => game == null || game.CurrentState == GameManager.State.Playing;

        private void AddCue(ActiveCue cue)
        {
            if (cue.Duration <= 0f || cue.Strength <= 0f) return;
            _cues.Add(cue);
            _urgentFlush = true;
        }

        // =====================================================================  Синтез кадра

        private void LateUpdate()
        {
            var dt = Time.unscaledDeltaTime;
            if (dt <= 0f) return;

            if (!vestEnabled || (cueing != null && cueing.EmergencyHold))
            {
                var neededTurnOff = _wasActive || _cues.Count > 0 || PeakMotorLevel > 0;
                _cues.Clear();
                _testWaveRemaining = 0f;
                ClearOutputState();
                if (neededTurnOff) _client?.TurnOffAll();
                return;
            }

            var state = game != null ? game.CurrentState : GameManager.State.Playing;
            var enteredPause = state == GameManager.State.Paused && _prevState != GameManager.State.Paused;
            _prevState = state;

            if (state == GameManager.State.Paused || state == GameManager.State.Menu)
            {
                for (var i = _cues.Count - 1; i >= 0; i--)
                {
                    if (_cues[i].ClearOnPause) _cues.RemoveAt(i);
                }

                if (enteredPause && !TestWaveActive)
                {
                    _client?.TurnOffAll();
                    _wasActive = false;
                }
            }

            Array.Clear(_front, 0, MotorsPerSide);
            Array.Clear(_back, 0, MotorsPerSide);
            _cueLabels.Clear();

            if (state == GameManager.State.Playing && rover != null)
            {
                SynthesizeContinuousGameplay(dt);
            }
            else
            {
                _smoothedAccel = Vector3.zero;
                _heartbeatPhase = 0f;
            }

            EvaluateTimedCues(dt);
            QuantizeAndTransmit();
        }

        private void SynthesizeContinuousGameplay(float dt)
        {
            var t = Time.unscaledTime;

            // 1. Рябь реголита под колёсами (тихо в полёте).
            if (rover.IsGrounded && rover.Speed > 2f && rumbleGain > 0.001f)
            {
                var rumble = Mathf.Clamp01((rover.SuspensionActivity - 0.12f) * 0.45f) * rover.Speed01 * rumbleGain;
                if (rumble > 0.02f)
                {
                    var noiseL = 0.72f + 0.28f * Mathf.PerlinNoise(t * 9f, 0.2f);
                    var noiseR = 0.72f + 0.28f * Mathf.PerlinNoise(0.8f, t * 9f);
                    for (var c = 0; c < Cols; c++)
                    {
                        var sideNoise = c < 2 ? noiseL : noiseR;
                        SetMax(_back, 3, c, rumble * sideNoise);
                        SetMax(_back, 4, c, rumble * sideNoise);
                        SetMax(_front, 4, c, rumble * 0.6f * sideNoise);
                    }
                    AddLabel("грунт");
                }
            }

            // 2. Ракетный ускоритель: тяга в спину + лёгкий резонанс внизу груди.
            if (rover.IsBoosting && boostGain > 0.001f)
            {
                var pulse = boostGain * (0.85f + 0.15f * Mathf.Sin(t * 75f));
                FillRowRange(_back, 2, 4, pulse);
                FillRow(_back, 1, pulse * 0.75f);
                FillRow(_back, 0, pulse * 0.45f);
                FillRowRange(_front, 3, 4, pulse * 0.20f);
                AddLabel("ускоритель");
            }

            // 3. Перегрузки от разгона, торможения и поворотов.
            _smoothedAccel = Vector3.Lerp(_smoothedAccel, rover.LocalAcceleration, 1f - Mathf.Exp(-dt / 0.15f));
            if (gForceGain > 0.001f)
            {
                var gAdded = false;
                if (-_smoothedAccel.z > 2.2f)
                {
                    var brakeCue = Mathf.Clamp01((-_smoothedAccel.z - 2.2f) / 8f) * gForceGain;
                    FillRowRange(_front, 0, 2, brakeCue);
                    gAdded = brakeCue > 0.02f;
                }
                else if (_smoothedAccel.z > 2.2f)
                {
                    var accelCue = Mathf.Clamp01((_smoothedAccel.z - 2.2f) / 8f) * gForceGain;
                    FillRowRange(_back, 1, 3, accelCue);
                    gAdded = accelCue > 0.02f;
                }

                if (Mathf.Abs(_smoothedAccel.x) > 2.2f)
                {
                    var latCue = Mathf.Clamp01((Mathf.Abs(_smoothedAccel.x) - 2.2f) / 8f) * gForceGain;
                    if (_smoothedAccel.x > 0f)
                    {
                        FillBlock(_front, 1, 3, 0, 1, latCue);
                        FillBlock(_back, 1, 3, 0, 1, latCue);
                    }
                    else
                    {
                        FillBlock(_front, 1, 3, 2, 3, latCue);
                        FillBlock(_back, 1, 3, 2, 3, latCue);
                    }
                    gAdded |= latCue > 0.02f;
                }

                if (gAdded) AddLabel("перегрузка");
            }

            // 4. Восходящая волна ремонта ретранслятора.
            if (mission != null && mission.InZone && !mission.TooFastToRepair && !mission.ReturningHome && mission.RepairProgress > 0.01f)
            {
                var bandRow = Mathf.Lerp(4f, 0f, Mathf.Clamp01(mission.RepairProgress));
                var carrier = 0.72f + 0.28f * Mathf.Sin(t * Mathf.PI * 2f * 4f);
                var amp = repairGain * carrier;
                for (var r = 0; r < Rows; r++)
                {
                    var w = Mathf.Clamp01(1f - Mathf.Abs(r - bandRow) * 0.68f);
                    if (w > 0f) FillRow(_front, r, amp * w);
                }
                AddLabel("ремонт");
            }

            // 5. Двойное сердцебиение при критическом уровне кислорода (< 20 с).
            if (game != null && game.Oxygen > 0f && game.Oxygen < 20f && oxygenPulseGain > 0.001f)
            {
                var period = Mathf.Lerp(0.85f, 1.45f, Mathf.Clamp01(game.Oxygen / 20f));
                _heartbeatPhase = (_heartbeatPhase + dt / period) % 1f;
                var phaseTime = _heartbeatPhase * period;

                var env = 0f;
                if (phaseTime >= 0f && phaseTime <= 0.12f)
                {
                    env = Mathf.Sin(phaseTime / 0.12f * Mathf.PI);
                }
                else if (phaseTime >= 0.20f && phaseTime <= 0.32f)
                {
                    env = 0.78f * Mathf.Sin((phaseTime - 0.20f) / 0.12f * Mathf.PI);
                }

                if (env > 0.02f)
                {
                    var amp = env * oxygenPulseGain;
                    for (var r = 1; r <= 2; r++)
                    {
                        SetMax(_front, r, 0, amp * 0.55f);
                        SetMax(_front, r, 1, amp);
                        SetMax(_front, r, 2, amp * 0.90f);
                    }
                    AddLabel("кислород!");
                }
            }
            else
            {
                _heartbeatPhase = 0f;
            }
        }

        private void EvaluateTimedCues(float dt)
        {
            var maxTestRemaining = 0f;

            for (var i = _cues.Count - 1; i >= 0; i--)
            {
                var cue = _cues[i];
                cue.Elapsed += dt;
                if (cue.Elapsed >= cue.Duration)
                {
                    _cues.RemoveAt(i);
                    continue;
                }

                _cues[i] = cue;
                var u = Mathf.Clamp01(cue.Elapsed / cue.Duration);

                switch (cue.Kind)
                {
                    case CueKind.TestWave:
                    {
                        maxTestRemaining = Mathf.Max(maxTestRemaining, cue.Duration - cue.Elapsed);
                        if (u < 0.5f)
                        {
                            var rowPos = (u * 2f) * (Rows - 1);
                            ApplyRowBand(_front, rowPos, cue.Strength);
                        }
                        else
                        {
                            var rowPos = ((u - 0.5f) * 2f) * (Rows - 1);
                            ApplyRowBand(_back, rowPos, cue.Strength);
                        }
                        AddLabel("тест");
                        break;
                    }

                    case CueKind.Countdown:
                    {
                        var env = Mathf.Sin(u * Mathf.PI);
                        var amp = cue.Strength * env;
                        if (cue.Go)
                        {
                            FillBlock(_front, 1, 2, 0, 3, amp);
                            FillBlock(_back, 1, 2, 0, 3, amp * 0.9f);
                        }
                        else
                        {
                            FillBlock(_front, 1, 2, 1, 2, amp);
                        }
                        AddLabel("отсчёт");
                        break;
                    }

                    case CueKind.Landed:
                    {
                        var env = Mathf.Sin(u * Mathf.PI) * (1f - u * 0.25f);
                        var rowCenter = Mathf.Lerp(4f, 0f, u);
                        var amp = cue.Strength * env;
                        ApplyRowBand(_front, rowCenter, amp * 0.9f);
                        ApplyRowBand(_back, rowCenter, amp);
                        AddLabel("приземление");
                        break;
                    }

                    case CueKind.Crash:
                    {
                        var env = (1f - u) * Mathf.Clamp01(u * 10f);
                        ApplyDirectionalImpact(cue.LocalDir, cue.Strength * env);
                        AddLabel("удар");
                        break;
                    }

                    case CueKind.MeteorBlast:
                    {
                        var env = (1f - u) * Mathf.Clamp01(u * 8f);
                        ApplyDirectionalImpact(cue.LocalDir, cue.Strength * env);
                        AddLabel("метеорит");
                        break;
                    }

                    case CueKind.MeteorDirect:
                    {
                        var env = (1f - u * 0.7f) * (0.65f + 0.35f * Mathf.Sin(u * Mathf.PI * 5f));
                        var amp = cue.Strength * env;
                        FillRowRange(_front, 0, 4, amp);
                        FillRowRange(_back, 0, 4, amp);
                        AddLabel("попадание");
                        break;
                    }

                    case CueKind.ShowerWarning:
                    {
                        var pulse = u < 0.42f ? Mathf.Sin(u / 0.42f * Mathf.PI)
                            : u > 0.56f ? Mathf.Sin((u - 0.56f) / 0.44f * Mathf.PI) : 0f;
                        var amp = cue.Strength * pulse;
                        if (amp > 0.01f)
                        {
                            FillRowRange(_front, 0, 1, amp);
                            FillRowRange(_back, 0, 1, amp);
                        }
                        AddLabel("метеориты");
                        break;
                    }

                    case CueKind.RelayRepaired:
                    {
                        var env = Mathf.Sin(u * Mathf.PI);
                        var rowCenter = Mathf.Lerp(4f, 0f, u);
                        var amp = cue.Strength * env;
                        ApplyRowBand(_front, rowCenter, amp);
                        ApplyRowBand(_back, rowCenter, amp);
                        AddLabel("связь");
                        break;
                    }

                    case CueKind.CanisterPickup:
                    {
                        var env = Mathf.Sin(u * Mathf.PI);
                        var rowCenter = Mathf.Lerp(3f, 1f, u);
                        ApplyRowBand(_front, rowCenter, cue.Strength * env);
                        AddLabel("баллон");
                        break;
                    }

                    case CueKind.Victory:
                    {
                        var subU = (u * 2f) % 1f;
                        var env = Mathf.Sin(subU * Mathf.PI);
                        var rowCenter = Mathf.Lerp(4f, 0f, subU);
                        var amp = cue.Strength * env;
                        ApplyRowBand(_front, rowCenter, amp);
                        ApplyRowBand(_back, rowCenter, amp);
                        AddLabel("победа");
                        break;
                    }

                    case CueKind.Failed:
                    {
                        var env = (1f - u) * Mathf.Clamp01(u * 4f);
                        var amp = cue.Strength * env;
                        FillBlock(_front, 1, 3, 0, 3, amp);
                        AddLabel("тревога");
                        break;
                    }
                }
            }

            _testWaveRemaining = maxTestRemaining;
        }

        private void ApplyDirectionalImpact(Vector3 localDir, float amp)
        {
            if (amp <= 0.01f) return;

            var frontW = localDir.z >= -0.2f ? Mathf.Lerp(0.45f, 1f, Mathf.InverseLerp(-0.2f, 0.7f, localDir.z)) : 0f;
            var backW = localDir.z <= 0.2f ? Mathf.Lerp(0.45f, 1f, Mathf.InverseLerp(0.2f, -0.7f, localDir.z)) : 0f;
            var leftW = localDir.x <= 0.2f ? Mathf.Lerp(0.50f, 1f, Mathf.InverseLerp(0.2f, -0.6f, localDir.x)) : 0f;
            var rightW = localDir.x >= -0.2f ? Mathf.Lerp(0.50f, 1f, Mathf.InverseLerp(-0.2f, 0.6f, localDir.x)) : 0f;

            for (var r = 0; r < Rows; r++)
            {
                var rowScale = r >= 1 && r <= 3 ? 1f : 0.65f;
                for (var c = 0; c < Cols; c++)
                {
                    var sideW = c < 2 ? leftW : rightW;
                    if (sideW <= 0f) continue;

                    if (frontW > 0f) SetMax(_front, r, c, amp * frontW * sideW * rowScale);
                    if (backW > 0f) SetMax(_back, r, c, amp * backW * sideW * rowScale);
                }
            }
        }

        private void QuantizeAndTransmit()
        {
            var peak = 0;

            for (var r = 0; r < Rows; r++)
            for (var c = 0; c < Cols; c++)
            {
                var srcIndex = r * Cols + c;
                var dstCol = mirrorLeftRight ? Cols - 1 - c : c;
                var dstIndex = r * Cols + dstCol;

                var fVal = Mathf.Clamp(Mathf.RoundToInt(Mathf.Clamp01(_front[srcIndex] * intensity) * 100f), 0, 100);
                var bVal = Mathf.Clamp(Mathf.RoundToInt(Mathf.Clamp01(_back[srcIndex] * intensity) * 100f), 0, 100);

                _frontOut[dstIndex] = fVal;
                _backOut[dstIndex] = bVal;

                if (fVal > peak) peak = fVal;
                if (bVal > peak) peak = bVal;
            }

            PeakMotorLevel = peak;
            ActiveCuesSummary = peak > 0 && _cueLabels.Count > 0 ? string.Join(", ", _cueLabels) : "";

            if (peak > 0)
            {
                var now = Time.unscaledTime;
                if (_urgentFlush || now >= _nextSendTime)
                {
                    _client?.SendMotors(_frontOut, _backOut, FrameDurationMillis);
                    _nextSendTime = now + SendInterval;
                    _urgentFlush = false;
                }

                _wasActive = true;
            }
            else if (_wasActive)
            {
                _client?.TurnOffAll();
                _wasActive = false;
                _urgentFlush = false;
            }
        }

        // =====================================================================  Вспомогательные сетки

        private void AddLabel(string label)
        {
            if (!_cueLabels.Contains(label)) _cueLabels.Add(label);
        }

        private static void SetMax(float[] grid, int row, int col, float value)
        {
            var idx = row * Cols + col;
            if (value > grid[idx]) grid[idx] = value;
        }

        private static void FillRow(float[] grid, int row, float value)
        {
            for (var c = 0; c < Cols; c++) SetMax(grid, row, c, value);
        }

        private static void FillRowRange(float[] grid, int rMin, int rMax, float value)
        {
            for (var r = rMin; r <= rMax; r++) FillRow(grid, r, value);
        }

        private static void FillBlock(float[] grid, int rMin, int rMax, int cMin, int cMax, float value)
        {
            for (var r = rMin; r <= rMax; r++)
            for (var c = cMin; c <= cMax; c++)
            {
                SetMax(grid, r, c, value);
            }
        }

        private static void ApplyRowBand(float[] grid, float rowCenter, float amp)
        {
            for (var r = 0; r < Rows; r++)
            {
                var w = Mathf.Clamp01(1f - Mathf.Abs(r - rowCenter) * 0.72f);
                if (w > 0f) FillRow(grid, r, amp * w);
            }
        }
    }
}
