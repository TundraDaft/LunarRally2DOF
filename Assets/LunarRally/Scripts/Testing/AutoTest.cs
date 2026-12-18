using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Futurift.Options;
using UnityEngine;

namespace LunarRally
{
    /// <summary>
    /// Автотест собранной игры. Запускается только ключами командной строки:
    ///  -autotest         — все режимы игры по сценарию (~1.5 мин) + проверка выходов на железо:
    ///                      пакеты FutuRift (кадр, экранирование, CRC), общая память 2DOF, пределы и скорость
    ///                      платформы, метрики комфорта, «провал» сквозь грунт, утечки объектов;
    ///  -autotestMission  — автопилот проходит миссию целиком, замер длительности и комфорта
    ///                      (-timescale N ускоряет прогон; метрики комфорта тогда не показательны).
    /// Пример: LunarRally2DOF.exe -batchmode -autotest -autotestOut C:\temp\out -seed 3
    /// </summary>
    [DefaultExecutionOrder(300)]
    public class AutoTest : MonoBehaviour
    {
        private const string BestTimeKey = "LunarRally2DOF.Survey.BestTime";
        private const string BestStarsKey = "LunarRally2DOF.Survey.BestStars";
        private const string CameraKey = "LunarRally2DOF.Camera";
        private const string VestEnabledKey = "LunarRally2DOF.Platform.v4.VestEnabled";
        private const string VestIntensityKey = "LunarRally2DOF.Platform.v4.VestIntensity";
        private const int FutuRiftPort = MotionPlatformBridge.TestPort;
        private const int VestPort = HapticVestController.TestPort;

        private string _outDir;
        private int _seed;
        private bool _missionMode;
        private float _timeScale = 1f;

        private float _originalBestTime = -1f;
        private int _originalBestStars = -1;
        private int _originalCamera = -1;
        private int _originalVestEnabled = -1;
        private float _originalVestIntensity = -1f;

        private GameManager _game;
        private MissionDirector _mission;
        private AutoPilot _autopilot;
        private MotionCueing _cueing;
        private MotionPlatformBridge _bridge;
        private PlatformTuner _tuner;
        private HapticVestController _vest;
        private VrSessionManager _vr;
        private VrHud _vrHud;
        private RoverCamera _roverCamera;
        private Camera _camera;
        private MoonTerrain _terrain;
        private GameInput _input;
        private RoverController _rover;

        private int _passed, _failed, _errors;

        // Мониторы (каждый кадр).
        private float _maxBodyTilt;
        private float _maxSpeedKmh, _maxAirTime, _maxAbsPitch, _maxAbsRoll;
        private bool _boostSeen, _nanSeen;
        private int _limitViolations, _rateViolations, _belowGround, _outOfArena;
        private float _prevPitch, _prevRoll;
        private float _distance;
        private Vector3 _lastPos;
        private float _lastOxygen;
        private int _frames;
        private float _frameTime;
        private int _udpCompareOk, _udpCompareBad;
        private float _nextCompare;
        private bool _suspendCompare;

        // Комфорт (только во время езды, платформа не на парковке).
        private bool _measureComfort;
        private float _comfortTime, _rateSq, _maxObservedRate, _bigAngleTime, _bodyRateSq, _heaveSq;

        // События.
        private int _collected, _oxygenIncreased, _impacts, _showers, _landings;

        // UDP-приёмник FutuRift.
        private UdpClient _udp;
        private Thread _udpThread;
        private volatile bool _udpRunning;
        private readonly object _udpLock = new();
        private int _udpPackets, _udpValid, _udpInvalid;
        private float _udpPitch, _udpRoll;

        // Свой дескриптор общей памяти, как у программы платформы: иначе после остановки плагина
        // Windows удалит именованную память вместе с последним дескриптором.
        private MemoryMappedFile _mmf;

        // Локальный WebSocket mock-сервер bHaptics Player.
        private TcpListener _vestListener;
        private Thread _vestAcceptThread;
        private volatile bool _vestServerRunning;
        private readonly object _vestLock = new();
        private readonly List<TcpClient> _vestClients = new();
        private int _vestPackets, _vestValid, _vestInvalid;
        private int _vestFrontFrames, _vestBackFrames, _vestTurnOffs, _vestMaxIntensity;
        private string _vestInvalidSample = "";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            var args = Environment.GetCommandLineArgs();
            var suite = Array.IndexOf(args, "-autotest") >= 0;
            var mission = Array.IndexOf(args, "-autotestMission") >= 0;
            if (!suite && !mission) return;

            var test = new GameObject("AutoTest").AddComponent<AutoTest>();
            test._missionMode = mission;
            test._outDir = Arg(args, "-autotestOut") ?? Path.Combine(Application.persistentDataPath, "autotest");
            test._seed = int.TryParse(Arg(args, "-seed"), out var s) ? s : 1;
            test._timeScale = float.TryParse(Arg(args, "-timescale"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var ts) ? Mathf.Clamp(ts, 0.1f, 8f) : 1f;
            UnityEngine.Random.InitState(test._seed);
        }

        private static string Arg(string[] args, string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        private IEnumerator Start()
        {
            Directory.CreateDirectory(_outDir);
            File.WriteAllText(LogPath, "");
            Application.logMessageReceived += OnLog;
            AudioListener.volume = 0f;
            _originalBestTime = PlayerPrefs.GetFloat(BestTimeKey, -1f);
            _originalBestStars = PlayerPrefs.GetInt(BestStarsKey, -1);
            _originalCamera = PlayerPrefs.GetInt(CameraKey, -1);
            _originalVestEnabled = PlayerPrefs.GetInt(VestEnabledKey, -1);
            _originalVestIntensity = PlayerPrefs.GetFloat(VestIntensityKey, -1f);

            _game = FindAnyObjectByType<GameManager>();
            _mission = FindAnyObjectByType<MissionDirector>();
            _autopilot = FindAnyObjectByType<AutoPilot>();
            _cueing = FindAnyObjectByType<MotionCueing>();
            _bridge = FindAnyObjectByType<MotionPlatformBridge>();
            _tuner = FindAnyObjectByType<PlatformTuner>();
            _vest = FindAnyObjectByType<HapticVestController>();
            _vr = FindAnyObjectByType<VrSessionManager>();
            _vrHud = FindAnyObjectByType<VrHud>();
            _roverCamera = FindAnyObjectByType<RoverCamera>();
            _camera = _roverCamera != null ? _roverCamera.ViewCamera : Camera.main;
            _terrain = FindAnyObjectByType<MoonTerrain>();
            _input = FindAnyObjectByType<GameInput>();
            _rover = _game != null ? _game.Rover : null;

            Log($"seed={_seed} batchmode={Application.isBatchMode} screen={Screen.width}x{Screen.height} mission={_missionMode} timescale={_timeScale}");
            Check("Сцена: все системы на месте",
                _game && _mission && _autopilot && _cueing && _bridge && _tuner && _vest && _vr && _vrHud && _roverCamera && _terrain && _input && _rover,
                $"game={_game != null} mission={_mission != null} autopilot={_autopilot != null} cueing={_cueing != null} bridge={_bridge != null} tuner={_tuner != null} vest={_vest != null} vr={_vr != null} vrHud={_vrHud != null}");
            if (_game == null || _rover == null || _tuner == null || _mission == null || _vest == null || _vr == null || _vrHud == null) yield break;

            // Кадр на Start() остальных компонентов, затем фиксируем настройки платформы и жилета:
            // тест не должен зависеть от того, что оператор накрутил клавишами.
            yield return null;
            _tuner.enabled = false;
            _bridge.Mode = MotionPlatformBridge.TwoDofMode.Cued;
            _bridge.InvertPitch = false;
            _bridge.InvertRoll = false;
            _cueing.EmergencyHold = false;
            _vest.VestEnabled = true;
            _vest.Intensity = 0.85f;
            _roverCamera.SetMode(RoverCamera.Mode.Cockpit);
            Log($"Маршрут: {_mission.Total} ретрансляторов, {_mission.RouteLength:0} м по прямой; сила платформы {_cueing.intensity * 100f:0}%, жилет {_vest.Intensity * 100f:0}%");

            _game.Canisters.CanisterCollected += _ => { _collected++; if (_game.Oxygen > _lastOxygen) _oxygenIncreased++; };
            _game.Meteors.Impact += (_, _, _) => _impacts++;
            _game.Meteors.ShowerStarted += () => _showers++;
            _rover.Landed += (_, _) => _landings++;

            StartUdpListener();
            StartVestMockServer();
            _lastPos = _rover.transform.position;

            if (_missionMode) yield return MissionRun();
            else yield return Suite();

            Finish();
        }

        // =================================================================== полный прогон миссии

        private IEnumerator MissionRun()
        {
            _autopilot.AutoStart = true;
            _autopilot.Engaged = true;
            yield return WaitUntil(() => _game.CurrentState == GameManager.State.Playing, 15f);
            Check("Миссия: старт", _game.CurrentState == GameManager.State.Playing, _game.CurrentState.ToString());
            _measureComfort = Mathf.Approximately(_timeScale, 1f);

            var splits = new List<string>();
            var lastCompleted = 0;
            var lastSplit = 0f;
            var timeout = 30f * 60f;
            var nextReport = 10f;
            var nextShot = 60f;
            var shot = 1;
            while (_game.CurrentState != GameManager.State.Victory && _game.MissionTime < timeout)
            {
                if (_game.CurrentState == GameManager.State.Playing && !Mathf.Approximately(Time.timeScale, _timeScale)) Time.timeScale = _timeScale;

                if (_mission.Completed != lastCompleted)
                {
                    lastCompleted = _mission.Completed;
                    var split = _game.MissionTime - lastSplit;
                    lastSplit = _game.MissionTime;
                    splits.Add($"{lastCompleted}:{GameManager.FormatTime(split)}");
                    Log($"  ретранслятор {lastCompleted} — {GameManager.FormatTime(_game.MissionTime)} (плечо {GameManager.FormatTime(split)}), " +
                        $"кислород {_game.Oxygen:0} с, баллонов {_game.CanistersCollected}, продолжений {_game.Continues}");
                }

                if (_game.MissionTime >= nextReport)
                {
                    Log($"t={_game.MissionTime:0} цель {_mission.Completed+1}, осталось {_mission.DistanceToTarget:0} м, позиция {_rover.Body.position}, скорость {_rover.SpeedKmh:0}, колёс {_rover.GroundedWheels}, руль {_input.Steer:0.0}, газ {_input.Throttle:0.0}, вращение {_rover.Body.angularVelocity.y:0.0}, up.y={_rover.transform.up.y:0.000}");
                    nextReport += 30f;
                }
                if (_game.MissionTime > nextShot)
                {
                    nextShot += 120f;
                    Capture($"m{shot++:00}_drive");
                }

                yield return null;
            }

            Time.timeScale = 1f;
            var victory = _game.CurrentState == GameManager.State.Victory;
            Log($"  база — {GameManager.FormatTime(_game.MissionTime)}; плечи: {string.Join(", ", splits)}");
            Capture("m99_victory");
            Check("Миссия: пройдена до конца", victory, $"{_game.CurrentState}, ретрансляторов {_mission.Completed}/{_mission.Total}");
            Check("Миссия: полный маршрут занимает 10–15 минут",
                victory && _game.MissionTime >= 600f && _game.MissionTime <= 900f,
                $"время езды {GameManager.FormatTime(_game.MissionTime)}, итог {GameManager.FormatTime(_game.TotalTime)}, звёзд {_game.Stars}, " +
                $"продолжений {_game.Continues}, баллонов {_game.CanistersCollected}, попаданий {_game.MeteorHits}, путь {_distance:0} м");
            Check("Миссия: кислорода хватило без продолжений", _game.Continues == 0, $"продолжений {_game.Continues}");
            ComfortChecks();
            CommonMonitorChecks();
        }

        // =================================================================== набор проверок

        private IEnumerator Suite()
        {
            // ============================================================ 1. Меню
            yield return new WaitForSecondsRealtime(1.5f);
            if (!(_vest.PlayerConnected && _vest.VestPaired))
                yield return WaitUntil(() => _vest.PlayerConnected && _vest.VestPaired, 3f);
            Capture("01_menu");
            Check("Меню: состояние Menu", _game.CurrentState == GameManager.State.Menu, _game.CurrentState.ToString());
            Check("Жилет bHaptics: подключён к серверу и сопряжён", _vest.PlayerConnected && _vest.VestPaired, _vest.Status);
            Check("Жилет bHaptics: в меню моторы выключены", _vest.PeakMotorLevel == 0, $"peak={_vest.PeakMotorLevel}");
            Check("Меню: внешний вид машины", _roverCamera.Showcase && _roverCamera.CurrentMode == RoverCamera.Mode.Chase,
                $"showcase={_roverCamera.Showcase}, вид {_roverCamera.CurrentMode}");
            Check("Меню: миссия сброшена, цель — ретранслятор 1", _mission.Completed == 0 && !_mission.ReturningHome,
                $"починено {_mission.Completed}, до цели {_mission.DistanceToTarget:0} м");
            Check("Меню: платформа запаркована", _cueing.IsParked && Mathf.Abs(_cueing.Pitch) < 0.01f && Mathf.Abs(_cueing.Roll) < 0.01f,
                $"pitch={_cueing.Pitch:0.000} roll={_cueing.Roll:0.000}");
            Check("Паспорт платформы: пределы ≤ 15°", _cueing.PitchLimit <= 15f && _cueing.RollLimit <= 15f, $"тангаж ±{_cueing.PitchLimit}°, крен ±{_cueing.RollLimit}°");
            Check("2DOF: выход активен", _bridge.TwoDofActive, _bridge.TwoDofStatus);
            Check("FutuRift: выход активен", _bridge.FutuRiftActive, _bridge.FutuRiftStatus);
            lock (_udpLock)
            {
                Check("FutuRift: пакеты идут ~20 Гц", _udpPackets >= 20, $"за 1.5 с пакетов: {_udpPackets}");
                Check("FutuRift: кадр и CRC корректны", _udpValid > 0 && _udpInvalid == 0, $"валидных={_udpValid} битых={_udpInvalid}");
                Check("FutuRift: в меню отправляется ноль", Mathf.Abs(_udpPitch) < 0.01f && Mathf.Abs(_udpRoll) < 0.01f, $"pitch={_udpPitch} roll={_udpRoll}");
            }

            var mmf = ReadMemoryMap(out var mmfError);
            Check("2DOF: в меню в памяти нули (углы и скорость)",
                mmf != null && Math.Abs(mmf[0]) < 0.01 && Math.Abs(mmf[1]) < 0.01 && Math.Abs(mmf[2]) < 0.01 && Math.Abs(mmf[3]) + Math.Abs(mmf[4]) + Math.Abs(mmf[5]) < 0.01,
                mmf != null ? Format(mmf) : mmfError);

            // Ручной тест осей (I/K/J/L у оператора) — здесь задаём углы напрямую.
            _cueing.ManualTest = new Vector2(8f, -6f);
            yield return new WaitForSecondsRealtime(2f);
            mmf = ReadMemoryMap(out mmfError);
            lock (_udpLock)
            {
                Check("Тест осей: платформа наклоняется в меню",
                    Mathf.Abs(_cueing.Pitch - 8f) < 0.5f && Mathf.Abs(_cueing.Roll + 6f) < 0.5f
                    && mmf != null && Math.Abs(mmf[0] - 8) < 0.6 && Math.Abs(mmf[2] + 6) < 0.6
                    && Mathf.Abs(_udpPitch - 8f) < 0.6f && Mathf.Abs(_udpRoll + 6f) < 0.6f,
                    $"cueing=({_cueing.Pitch:0.0}; {_cueing.Roll:0.0}) 2DOF={(mmf != null ? Format(mmf) : mmfError)} FutuRift=({_udpPitch:0.0}; {_udpRoll:0.0})");
            }

            _bridge.InvertPitch = true;
            _bridge.InvertRoll = true;
            yield return new WaitForSecondsRealtime(0.4f);
            mmf = ReadMemoryMap(out mmfError);
            lock (_udpLock)
            {
                Check("Инверсия осей (F3/F4): знак меняется на обоих выходах",
                    mmf != null && Math.Abs(mmf[0] + 8) < 0.6 && Math.Abs(mmf[2] - 6) < 0.6
                    && Mathf.Abs(_udpPitch + 8f) < 0.6f && Mathf.Abs(_udpRoll - 6f) < 0.6f,
                    $"2DOF={(mmf != null ? Format(mmf) : mmfError)} FutuRift=({_udpPitch:0.0}; {_udpRoll:0.0})");
            }

            _bridge.InvertPitch = false;
            _bridge.InvertRoll = false;

            _cueing.EmergencyHold = true;
            yield return new WaitForSecondsRealtime(1.6f);
            Check("Аварийный стоп (F8): платформа уходит в ноль", Mathf.Abs(_cueing.Pitch) < 0.5f && Mathf.Abs(_cueing.Roll) < 0.5f,
                $"pitch={_cueing.Pitch:0.00} roll={_cueing.Roll:0.00} при заданном тесте 8°/−6°");
            _cueing.EmergencyHold = false;
            _cueing.ManualTest = Vector2.zero;
            yield return new WaitForSecondsRealtime(1.2f);

            int frontBeforeTest, backBeforeTest, turnOffsBeforeTest;
            lock (_vestLock)
            {
                frontBeforeTest = _vestFrontFrames;
                backBeforeTest = _vestBackFrames;
                turnOffsBeforeTest = _vestTurnOffs;
            }
            _vest.TriggerTestWave();
            _tuner.PanelVisible = true;
            yield return new WaitForSecondsRealtime(0.45f);
            Capture("01b_operator");
            yield return new WaitForSecondsRealtime(1.55f);
            yield return WaitUntil(() => _vest.PeakMotorLevel == 0 && _vestTurnOffs > turnOffsBeforeTest, 1f);
            _tuner.PanelVisible = false;
            lock (_vestLock)
            {
                Check("Жилет тест: волны прошли по груди и спине, затем выключились",
                    _vestFrontFrames > frontBeforeTest && _vestBackFrames > backBeforeTest
                    && _vestTurnOffs > turnOffsBeforeTest && _vest.PeakMotorLevel == 0 && _vestInvalid == 0,
                    $"front={_vestFrontFrames - frontBeforeTest}, back={_vestBackFrames - backBeforeTest}, turnOff={_vestTurnOffs - turnOffsBeforeTest}, peak={_vest.PeakMotorLevel}, invalid={_vestInvalid}");
            }

            // В меню машина, заехавшая в баллон, не должна его «съесть».
            var canister = _game.Canisters.Active[0];
            _rover.Teleport(canister.transform.position, Quaternion.identity);
            yield return new WaitForSecondsRealtime(0.5f);
            Check("Меню: баллон не подбирается вне игры", canister != null && _collected == 0 && _game.Canisters.Active.Count == 5,
                $"баллон цел={canister != null}, подобрано {_collected}, на карте {_game.Canisters.Active.Count}");

            // Зажатая педаль газа не должна сама запускать игру.
            _input.SetOverride(0f, 1f, 0f, false);
            _game.EnterMenu();
            yield return new WaitForSecondsRealtime(1f);
            Check("Старт: зажатый газ сам игру не запускает", _game.CurrentState == GameManager.State.Menu, _game.CurrentState.ToString());

            // ============================================================ 2. Старт и отсчёт
            var objectsAtStart = FindObjectsByType<Transform>(FindObjectsSortMode.None).Length;
            _input.SetOverride(0f, 0f, 0f, false);
            yield return new WaitForSecondsRealtime(0.2f);
            _input.SetOverride(0f, 1f, 0f, false);
            yield return WaitUntil(() => _game.CurrentState != GameManager.State.Menu, 2f);
            Check("Старт: отпустил и нажал газ → обратный отсчёт", _game.CurrentState == GameManager.State.Countdown,
                $"{_game.CurrentState}, осталось {_game.CountdownLeft:0.0} с");
            var countdownPos = _rover.transform.position;
            yield return new WaitForSecondsRealtime(1.5f);
            Check("Отсчёт: машина стоит на колёсах без падения (газ в пол), платформа ожила",
                _game.CurrentState == GameManager.State.Countdown && !_rover.ControlsEnabled && !_cueing.Parked
                && FlatDistance(_rover.transform.position, countdownPos) < 0.5f && Mathf.Abs(_rover.transform.position.y - countdownPos.y) < 0.4f,
                $"{_game.CurrentState}, сдвиг {FlatDistance(_rover.transform.position, countdownPos):0.00} м, просадка {countdownPos.y - _rover.transform.position.y:0.00} м");
            Capture("02_countdown");
            yield return WaitUntil(() => _game.CurrentState == GameManager.State.Playing, 5f);
            Check("Старт: после отсчёта игра началась", _game.CurrentState == GameManager.State.Playing && _rover.ControlsEnabled, _game.CurrentState.ToString());
            Check($"Старт: кислород {_game.StartOxygen:0} с, миссия с нуля, 5 баллонов по пути",
                Mathf.Abs(_game.Oxygen - _game.StartOxygen) < 1f && _mission.Completed == 0 && _game.Canisters.Active.Count == 5 && _game.TotalTime < 1f,
                $"O2={_game.Oxygen:0.0} починено={_mission.Completed} баллонов={_game.Canisters.Active.Count} время={_game.TotalTime:0.0}");
            Check("Старт: баллоны лежат в сторону цели",
                CanistersTowardTarget(out var towardInfo), towardInfo);
            _input.ClearOverride();

            // ============================================================ 3. Ремонт ретранслятора
            _autopilot.Engaged = false;
            // Проезд через кольцо на скорости — в 4 м сбоку от мачты, чтобы не врезаться в неё.
            var direction = _rover.transform.forward;
            direction.y = 0f;
            direction.Normalize();
            var fastStart = _mission.TargetPosition - direction * 12f + Vector3.Cross(Vector3.up, direction) * 4f;
            _rover.Teleport(SurfaceAbove(fastStart), Quaternion.LookRotation(direction));
            _rover.Body.linearVelocity = direction * 9f;
            var tooFastSeen = false;
            var maxProgressFast = 0f;
            for (var t = 0f; t < 1.6f; t += Time.unscaledDeltaTime)
            {
                if (_mission.TooFastToRepair) tooFastSeen = true;
                if (_mission.InZone && _rover.Speed > _mission.MaxRepairSpeed) maxProgressFast = Mathf.Max(maxProgressFast, _mission.RepairProgress);
                yield return null;
            }

            Check("Ремонт: на ходу не чинится, игрок видит подсказку", tooFastSeen && maxProgressFast < 0.05f,
                $"«слишком быстро» замечено={tooFastSeen}, прогресс на скорости {maxProgressFast:0.00}");

            var oxygenBeforeRepair = _game.Oxygen;
            _rover.Teleport(SurfaceAbove(_mission.TargetPosition + Vector3.right * 4f), _rover.transform.rotation);
            yield return WaitUntil(() => _mission.Completed >= 1, 7f);
            Check("Ремонт: остановка в кольце чинит ретранслятор 1", _mission.Completed == 1 && !_mission.ReturningHome,
                $"починено {_mission.Completed}, цель «{_mission.TargetLabel}», до неё {_mission.DistanceToTarget:0} м");
            Check("Ремонт: ретранслятор пополняет кислород", _game.Oxygen > oxygenBeforeRepair + 30f,
                $"O2 {oxygenBeforeRepair:0.0} → {_game.Oxygen:0.0}");
            Capture("03_repaired");

            // Баллон: ставим машину прямо в него.
            OxygenCanister plain = null;
            foreach (var c in _game.Canisters.Active)
            {
                if (c != null) plain = c;
            }

            if (plain != null)
            {
                _game.SetOxygen(60f);
                var collectedBefore = _game.CanistersCollected;
                var oxygenBefore = _game.Oxygen;
                _rover.Teleport(plain.transform.position + Vector3.up * 0.5f, Quaternion.identity);
                yield return WaitUntil(() => _game.CanistersCollected > collectedBefore, 2f);
                Check("Баллон: подбор даёт +30 с кислорода, на карте снова 5",
                    _game.CanistersCollected == collectedBefore + 1 && _game.Oxygen > oxygenBefore + 25f && _game.Canisters.Active.Count == 5,
                    $"баллонов {collectedBefore}→{_game.CanistersCollected}, O2 {oxygenBefore:0.0}→{_game.Oxygen:0.0}");
            }

            // ============================================================ 4. Езда и метеориты
            _game.SetOxygen(150f);
            _mission.SetCompleted(2); // метеориты начинаются со второго ретранслятора
            _autopilot.Engaged = true;
            _distance = 0f;
            _measureComfort = true;
            int vestValidBeforeDrive;
            lock (_vestLock) vestValidBeforeDrive = _vestValid;
            yield return new WaitForSecondsRealtime(5f);
            Capture("04_drive");
            _game.Meteors.StartShower();
            yield return new WaitForSecondsRealtime(5f);
            Capture("05_meteors");
            yield return new WaitForSecondsRealtime(6f);

            Check("Езда: машина проехала > 80 м", _distance > 80f, $"{_distance:0} м");
            Check("Езда: скорость 30–75 км/ч", _maxSpeedKmh > 30f && _maxSpeedKmh < 75f, $"макс {_maxSpeedKmh:0} км/ч");
            Check("Метеориты: дождь идёт после 2-го ретранслятора", _game.Meteors.Running && _showers >= 1, $"running={_game.Meteors.Running}, дождей {_showers}");
            Check("Метеориты: были взрывы", _impacts >= 2, _impacts.ToString());
            Check("Платформа: ощутимо отрабатывает рельеф (> 4.5°)", _maxAbsPitch > 4.5f || _maxAbsRoll > 4.5f, $"макс. тангаж {_maxAbsPitch:0.0}°, крен {_maxAbsRoll:0.0}°");
            lock (_vestLock)
            {
                Check("Жилет: реагирует на езду и метеориты",
                    _vestValid > vestValidBeforeDrive + 5 && _vestInvalid == 0,
                    $"кадров {_vestValid - vestValidBeforeDrive}, битых {_vestInvalid}");
            }

            // ============================================================ 5. Режимы данных 2DOF
            mmf = ReadMemoryMap(out mmfError);
            Check("2DOF «с перегрузками»: углы совпадают, курс и скорость = 0",
                mmf != null && Math.Abs(mmf[0] - _bridge.SentPitch) < 6 && Math.Abs(mmf[1]) < 0.05 && Math.Abs(mmf[2] - _bridge.SentRoll) < 6
                && Math.Abs(mmf[3]) + Math.Abs(mmf[4]) + Math.Abs(mmf[5]) < 0.05
                && Math.Abs(mmf[0]) <= 15.01 && Math.Abs(mmf[2]) <= 15.01,
                mmf != null ? $"{Format(mmf)} | cueing pitch={_bridge.SentPitch:0.00} roll={_bridge.SentRoll:0.00}" : mmfError);

            _suspendCompare = true;
            _bridge.Mode = MotionPlatformBridge.TwoDofMode.TiltOnly;
            yield return new WaitForSecondsRealtime(0.3f);
            mmf = ReadMemoryMap(out mmfError);
            var localVel = _rover.transform.InverseTransformDirection(_rover.Body.linearVelocity);
            Check("2DOF «наклон + скорость»: наклон ≤ 15° и локальная скорость (курс = 0)",
                mmf != null && Math.Abs(mmf[0] - _cueing.TiltPitch) < 6 && Math.Abs(mmf[1]) < 0.05 && Math.Abs(mmf[2] - _cueing.TiltRoll) < 6
                && (new Vector3((float)mmf[3], (float)mmf[4], (float)mmf[5]) - localVel).magnitude < 4f
                && Math.Abs(mmf[0]) <= 15.01 && Math.Abs(mmf[2]) <= 15.01,
                mmf != null ? $"{Format(mmf)} | tilt=({_cueing.TiltPitch:0.00}; {_cueing.TiltRoll:0.00}) localV={localVel}" : mmfError);

            _bridge.Mode = MotionPlatformBridge.TwoDofMode.RawSample;
            yield return new WaitForSecondsRealtime(0.3f);
            mmf = ReadMemoryMap(out mmfError);
            var raw = _cueing.RawAngles;
            var worldVel = _rover.Body.linearVelocity;
            Check("2DOF «как в примере плагина»: сырые углы и мировая скорость",
                mmf != null && Math.Abs(Mathf.DeltaAngle((float)mmf[0], raw.x)) < 12 && Math.Abs(Mathf.DeltaAngle((float)mmf[1], raw.y)) < 15
                && Math.Abs(Mathf.DeltaAngle((float)mmf[2], raw.z)) < 12
                && (new Vector3((float)mmf[3], (float)mmf[4], (float)mmf[5]) - worldVel).magnitude < 4f,
                mmf != null ? $"{Format(mmf)} | raw={raw} worldV={worldVel}" : mmfError);
            _bridge.Mode = MotionPlatformBridge.TwoDofMode.Cued;
            _suspendCompare = false;

            // ============================================================ 6. Пауза
            var pausePos = _rover.transform.position;
            int vestTurnOffsBeforePause;
            lock (_vestLock) vestTurnOffsBeforePause = _vestTurnOffs;
            _game.SetPaused(true);
            Check("Пауза: timeScale = 0", Time.timeScale == 0f && _game.CurrentState == GameManager.State.Paused, $"{Time.timeScale} {_game.CurrentState}");
            yield return new WaitForSecondsRealtime(3f);
            Capture("06_pause");
            yield return new WaitForEndOfFrame();
            yield return null;
            Check("Пауза: платформа уехала в ноль", Mathf.Abs(_cueing.Pitch) < 1f && Mathf.Abs(_cueing.Roll) < 1f, $"pitch={_cueing.Pitch:0.00} roll={_cueing.Roll:0.00}");
            lock (_vestLock)
            {
                Check("Пауза: жилет погашен", _vest.PeakMotorLevel == 0 && _vestTurnOffs > vestTurnOffsBeforePause,
                    $"peak={_vest.PeakMotorLevel}, turnOff={_vestTurnOffs - vestTurnOffsBeforePause}");
            }
            mmf = ReadMemoryMap(out mmfError);
            lock (_udpLock)
            {
                Check("Пауза: оба выхода получают ~0",
                    Mathf.Abs(_udpPitch) < 1f && Mathf.Abs(_udpRoll) < 1f && mmf != null && Math.Abs(mmf[0]) < 0.5 && Math.Abs(mmf[1]) < 0.5 && Math.Abs(mmf[2]) < 0.5
                    && Math.Abs(mmf[3]) + Math.Abs(mmf[4]) + Math.Abs(mmf[5]) < 0.01,
                    $"FutuRift=({_udpPitch:0.00}; {_udpRoll:0.00}) 2DOF={(mmf != null ? Format(mmf) : mmfError)}");
            }

            Check("Пауза: мир стоит", (_rover.transform.position - pausePos).magnitude < 0.05f, $"сдвиг {(_rover.transform.position - pausePos).magnitude:0.000} м");
            _game.SetPaused(false);
            Check("Пауза: игра продолжилась", Time.timeScale == 1f && _game.CurrentState == GameManager.State.Playing, _game.CurrentState.ToString());

            // ============================================================ 7. Аварийный стоп на ходу
            yield return new WaitForSecondsRealtime(2f);
            _cueing.EmergencyHold = true;
            yield return new WaitForSecondsRealtime(2.5f);
            mmf = ReadMemoryMap(out mmfError);
            Check("Аварийный стоп на ходу: платформа в нуле, игра идёт",
                Mathf.Abs(_cueing.Pitch) < 0.5f && Mathf.Abs(_cueing.Roll) < 0.5f && _game.CurrentState == GameManager.State.Playing
                && mmf != null && Math.Abs(mmf[0]) < 0.5 && Math.Abs(mmf[2]) < 0.5,
                $"pitch={_cueing.Pitch:0.00} roll={_cueing.Roll:0.00} скорость машины {_rover.SpeedKmh:0} км/ч, 2DOF={(mmf != null ? Format(mmf) : mmfError)}");
            Check("Аварийный стоп на ходу: жилет в нуле", _vest.PeakMotorLevel == 0, $"peak={_vest.PeakMotorLevel}");
            _cueing.EmergencyHold = false;

            // ============================================================ 8. Переворот
            _measureComfort = false;
            _autopilot.Engaged = false;
            var drop = _rover.transform.position;
            drop.y = _terrain.WorldHeight(drop) + 2.5f;
            _rover.Teleport(drop, Quaternion.Euler(15f, 40f, 175f));
            Check("Возврат на маршрут сохраняет вертикаль", _rover.transform.up.y > 0.999f, $"up.y={_rover.transform.up.y:0.000}");
            var worstTilt = 0f;
            for (var i = 0; i < 65; i++)
            {
                _rover.Body.AddTorque(new Vector3(12f, 0.25f, -9f), ForceMode.VelocityChange);
                yield return new WaitForFixedUpdate();
                worstTilt = Mathf.Max(worstTilt, Vector3.Angle(_rover.Body.rotation * Vector3.up, Vector3.up));
            }
            Check("Импульсы тангажа и крена при падении и посадке", worstTilt < 1f, $"максимальный наклон {worstTilt:0.00}°");
            yield return WaitUntil(() => _rover.IsGrounded, 4f);
            Check("Колёса снова держат машину", _rover.IsGrounded, $"контактов {_rover.GroundedWheels}");

            _rover.Teleport(_rover.transform.position + Vector3.up * 2f, Quaternion.Euler(0f, 30f, 95f));
            _rover.ResetUpright();
            var groundY = _terrain.WorldHeight(_rover.transform.position);
            Check("Кнопка «на колёса»: ровно и над грунтом", Vector3.Dot(_rover.transform.up, Vector3.up) > 0.99f && _rover.transform.position.y > groundY,
                $"up·Y={Vector3.Dot(_rover.transform.up, Vector3.up):0.000} y={_rover.transform.position.y:0.0} грунт={groundY:0.0}");
            yield return new WaitForSecondsRealtime(1f);

            // ============================================================ 8б. Ровная площадка и автовыравнивание
            _autopilot.Engaged = false;
            var padStart = _terrain.SurfacePoint(0f, 0f) + Vector3.up * 1.0f;
            _rover.Teleport(padStart, Quaternion.Euler(0f, 90f, 0f));
            _input.SetOverride(0f, 0f, 0f, false);
            yield return new WaitForSecondsRealtime(0.4f);
            _input.SetOverride(0f, 1f, 0f, false);
            yield return new WaitForSecondsRealtime(0.8f);
            mmf = ReadMemoryMap(out mmfError);
            Check("Ровный грунт (восток): нет паразитного крена и боковой скорости",
                Mathf.Abs(_cueing.Roll) < 0.5f && mmf != null && Math.Abs(mmf[2]) < 0.5
                && Math.Abs(mmf[3]) + Math.Abs(mmf[4]) + Math.Abs(mmf[5]) < 0.05,
                $"roll={_cueing.Roll:0.00}°, 2DOF={(mmf != null ? Format(mmf) : mmfError)}");

            _input.SetOverride(0f, 0f, 1f, false);
            yield return WaitUntil(() => _rover.ForwardSpeed <= 1.0f, 2f);
            _input.SetOverride(0f, 0f, 0f, false);
            yield return new WaitForSecondsRealtime(1.5f);
            _input.ClearOverride();
            mmf = ReadMemoryMap(out mmfError);
            Check("Остановка на ровном месте: платформа выровнялась в ноль",
                Mathf.Abs(_cueing.Pitch) < 0.1f && Mathf.Abs(_cueing.Roll) < 0.1f
                && mmf != null && Math.Abs(mmf[0]) < 0.1 && Math.Abs(mmf[1]) < 0.1 && Math.Abs(mmf[2]) < 0.1
                && Math.Abs(mmf[3]) + Math.Abs(mmf[4]) + Math.Abs(mmf[5]) < 0.05,
                $"pitch={_cueing.Pitch:0.000}° roll={_cueing.Roll:0.000}° 2DOF={(mmf != null ? Format(mmf) : mmfError)}");

            // ============================================================ 9. Ускоритель
            var energyBefore = _rover.BoostEnergy;
            int backBeforeBoost;
            lock (_vestLock) backBeforeBoost = _vestBackFrames;
            for (var t = 0f; t < 1.5f; t += Time.unscaledDeltaTime)
            {
                _input.SetOverride(0f, 1f, 0f, true);
                yield return null;
            }

            Check("Ускоритель: включается и тратит топливо", _boostSeen && _rover.BoostEnergy < energyBefore - 0.2f,
                $"было {energyBefore:0.00} стало {_rover.BoostEnergy:0.00}");
            lock (_vestLock)
            {
                Check("Жилет ускоритель: активны моторы спины", _vestBackFrames > backBeforeBoost,
                    $"back кадров {_vestBackFrames - backBeforeBoost}");
            }
            _input.ClearOverride();

            // ============================================================ 10. Край арены
            var edge = _terrain.transform.position + new Vector3(_terrain.Size * 0.5f - 4f, 0f, 0f);
            edge.y = _terrain.WorldHeight(edge) + 3f;
            _rover.Teleport(edge, Quaternion.identity);
            yield return null;
            yield return null;
            var fromCenter = _rover.transform.position - _terrain.transform.position;
            fromCenter.y = 0f;
            Check("Край карты: машину возвращает в зону миссии", fromCenter.magnitude < _terrain.PlayableRadius,
                $"{fromCenter.magnitude:0} м от центра при радиусе зоны {_terrain.PlayableRadius:0} м");
            _outOfArena = 0;
            _autopilot.Engaged = true;
            _measureComfort = true;
            yield return new WaitForSecondsRealtime(2f);

            // ============================================================ 11. Камеры
            _roverCamera.SetMode(RoverCamera.Mode.Chase);
            yield return new WaitForSecondsRealtime(2f);
            Capture("07_chase");
            var chaseDistance = Vector3.Distance(_camera.transform.position, _rover.transform.position);
            Check("Камера: вид сзади", _roverCamera.CurrentMode == RoverCamera.Mode.Chase && chaseDistance > 5f && chaseDistance < 25f, $"{chaseDistance:0.0} м");
            _roverCamera.Toggle();
            yield return new WaitForSecondsRealtime(1.5f);
            var pilotDistance = Vector3.Distance(_camera.transform.position, _rover.transform.position);
            var pilotAlignment = Vector3.Dot(_camera.transform.forward, _rover.transform.forward);
            Check("Камера: вид из кабины следует за корпусом",
                _roverCamera.CurrentMode == RoverCamera.Mode.Cockpit && pilotDistance < 3.5f && pilotAlignment > 0.9f,
                $"{pilotDistance:0.0} м до центра, соосность {pilotAlignment:0.00}");
            Check("Камера: угол обзора не меняется от скорости", Mathf.Abs(_camera.fieldOfView - 62f) < 0.5f, $"FOV {_camera.fieldOfView:0.0}°");

            // ============================================================ 11b. VR-риг, центровка и World-Space HUD
            Check("VR: в автотесте XR отключён, работает монитор",
                _vr.DisabledByArgs && !_vr.IsVrActive && _vr.PoseDriver != null && !_vr.PoseDriver.enabled,
                $"status=«{_vr.Status}», poseDriver={_vr.PoseDriver != null}, enabled={_vr.PoseDriver != null && _vr.PoseDriver.enabled}");

            _camera.transform.SetLocalPositionAndRotation(new Vector3(0.25f, 1.15f, -0.35f), Quaternion.Euler(12f, 67f, -4f));
            _vr.RecenterHead();
            var rigPos = _roverCamera.transform.InverseTransformPoint(_camera.transform.position);
            var rigFwd = _roverCamera.transform.InverseTransformDirection(_camera.transform.forward);
            var yawErr = Mathf.Abs(Mathf.Atan2(rigFwd.x, rigFwd.z) * Mathf.Rad2Deg);
            var pitchErr = Mathf.Abs(-Mathf.Asin(Mathf.Clamp(rigFwd.y, -1f, 1f)) * Mathf.Rad2Deg - 12f);
            _vr.RecenterHead();
            var rigPos2 = _roverCamera.transform.InverseTransformPoint(_camera.transform.position);
            var rigFwd2 = _roverCamera.transform.InverseTransformDirection(_camera.transform.forward);
            var yawErr2 = Mathf.Abs(Mathf.Atan2(rigFwd2.x, rigFwd2.z) * Mathf.Rad2Deg);
            var pitchErr2 = Mathf.Abs(-Mathf.Asin(Mathf.Clamp(rigFwd2.y, -1f, 1f)) * Mathf.Rad2Deg - 12f);
            Check("VR: центровка обнуляет смещение и курс (и идемпотентна при повторе)",
                rigPos.magnitude < 0.01f && yawErr < 0.5f && pitchErr < 0.5f
                && rigPos2.magnitude < 0.01f && yawErr2 < 0.5f && pitchErr2 < 0.5f,
                $"1: pos={rigPos} yaw={yawErr:0.00}° pitch={pitchErr:0.00}° | 2: pos={rigPos2} yaw={yawErr2:0.00}° pitch={pitchErr2:0.00}°");
            _camera.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
            if (_camera.transform.parent != null) _camera.transform.parent.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);

            var hudOffInitially = _vrHud.RootCanvas != null && !_vrHud.RootCanvas.enabled;
            _vrHud.ForceVisibleForTest = true;
            yield return null;
            var hudOnForVr = _vrHud.RootCanvas != null && _vrHud.RootCanvas.enabled && _vrHud.RootCanvas.renderMode == RenderMode.WorldSpace;
            _vrHud.ForceVisibleForTest = false;
            yield return null;
            var hudOffAgain = _vrHud.RootCanvas != null && !_vrHud.RootCanvas.enabled;
            Check("VR HUD: World-Space Canvas включается для шлема и скрыт на мониторе",
                hudOffInitially && hudOnForVr && hudOffAgain,
                $"initOff={hudOffInitially}, on={hudOnForVr}, off={hudOffAgain}");

            // ============================================================ 12. Остановка и запуск выходов
            _suspendCompare = true;
            _bridge.enabled = false;
            yield return new WaitForSecondsRealtime(0.4f);
            lock (_udpLock)
            {
                Check("Выход из игры: FutuRift напоследок получает ноль", Mathf.Abs(_udpPitch) < 0.01f && Mathf.Abs(_udpRoll) < 0.01f,
                    $"последний пакет pitch={_udpPitch:0.000} roll={_udpRoll:0.000}");
            }

            mmf = ReadMemoryMap(out mmfError);
            Check("Выход из игры: в памяти 2DOF остаётся ноль", mmf != null && Math.Abs(mmf[0]) < 0.01 && Math.Abs(mmf[2]) < 0.01, mmf != null ? Format(mmf) : mmfError);
            int packetsBefore;
            lock (_udpLock) packetsBefore = _udpPackets;
            _bridge.enabled = true;
            yield return new WaitForSecondsRealtime(1f);
            lock (_udpLock)
            {
                Check("Выходы: повторный запуск работает", _bridge.FutuRiftActive && _bridge.TwoDofActive && _udpPackets > packetsBefore + 10,
                    $"новых пакетов {_udpPackets - packetsBefore}");
            }

            // Нет COM-порта: FutuRift должен честно сообщить об ошибке, а игра — продолжить работу.
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var bridgeType = typeof(MotionPlatformBridge);
            var transportField = bridgeType.GetField("futuRiftTransport", flags);
            var comOptions = (ComPortOptions)bridgeType.GetField("comPort", flags).GetValue(_bridge);
            var originalCom = comOptions.comPort;
            var errorsBeforeCom = _errors;
            _bridge.enabled = false;
            transportField.SetValue(_bridge, MotionPlatformBridge.Transport.ComPort);
            comOptions.comPort = 99;
            _bridge.enabled = true;
            yield return new WaitForSecondsRealtime(0.5f);
            Check("FutuRift COM: нет порта → ошибка в статусе, игра и 2DOF работают",
                !_bridge.FutuRiftActive && _bridge.FutuRiftStatus.StartsWith("ошибка") && _bridge.TwoDofActive && _errors == errorsBeforeCom
                && _game.CurrentState == GameManager.State.Playing,
                $"статус «{_bridge.FutuRiftStatus}», 2DOF={_bridge.TwoDofActive}, новых ошибок {_errors - errorsBeforeCom}");
            _bridge.enabled = false;
            transportField.SetValue(_bridge, MotionPlatformBridge.Transport.Udp);
            comOptions.comPort = originalCom;
            _bridge.enabled = true;
            yield return new WaitForSecondsRealtime(0.5f);
            Check("FutuRift: возврат на UDP", _bridge.FutuRiftActive && _bridge.FutuRiftStatus.StartsWith("UDP"), _bridge.FutuRiftStatus);
            _suspendCompare = false;

            // Низкий кислород: пульс сердца на груди, затем восстановление запаса.
            var savedOxygen = _game.Oxygen;
            int frontBeforeO2;
            lock (_vestLock) frontBeforeO2 = _vestFrontFrames;
            _game.SetOxygen(12f);
            yield return new WaitForSecondsRealtime(1.4f);
            lock (_vestLock)
            {
                Check("Жилет низкий кислород: пульс на груди", _vestFrontFrames > frontBeforeO2,
                    $"front кадров {_vestFrontFrames - frontBeforeO2}");
            }
            _game.SetOxygen(savedOxygen);

            // Жилет: выключение, повторный запуск и работа без bHaptics Player.
            int turnOffsBeforeDisable;
            lock (_vestLock) turnOffsBeforeDisable = _vestTurnOffs;
            _vest.enabled = false;
            yield return new WaitForSecondsRealtime(0.4f);
            lock (_vestLock)
            {
                Check("Жилет выключение: отправлен turnOffAll, уровень 0",
                    _vestTurnOffs > turnOffsBeforeDisable && _vest.PeakMotorLevel == 0 && !_vest.PlayerConnected,
                    $"turnOff={_vestTurnOffs - turnOffsBeforeDisable}, peak={_vest.PeakMotorLevel}, connected={_vest.PlayerConnected}");
            }

            _vest.enabled = true;
            yield return WaitUntil(() => _vest.PlayerConnected && _vest.VestPaired, 3f);
            Check("Жилет: повторное подключение работает", _vest.PlayerConnected && _vest.VestPaired, _vest.Status);

            var errorsBeforeOffline = _errors;
            StopVestMockServer();
            yield return new WaitForSecondsRealtime(0.6f);
            Check("Жилет без bHaptics Player: нет ошибок, игра продолжается",
                !_vest.PlayerConnected && _errors == errorsBeforeOffline && _game.CurrentState == GameManager.State.Playing,
                $"статус «{_vest.Status}», новых ошибок {_errors - errorsBeforeOffline}");

            StartVestMockServer();
            yield return WaitUntil(() => _vest.PlayerConnected && _vest.VestPaired, 3f);
            Check("Жилет: автопереподключение при появлении Player", _vest.PlayerConnected && _vest.VestPaired, _vest.Status);

            // ============================================================ 13. Неудача и продолжение
            _measureComfort = false;
            _autopilot.Engaged = false;
            var completedBeforeFail = _mission.Completed;
            _rover.Teleport(_rover.transform.position + Vector3.up * 0.2f, _rover.transform.rotation); // стоп: иначе по инерции подберёт баллон с маршрута
            _game.SetOxygen(0.3f);
            yield return WaitUntil(() => _game.CurrentState == GameManager.State.Failed, 3f);
            Check("Неудача: кислород кончился → экран продолжения", _game.CurrentState == GameManager.State.Failed && !_rover.ControlsEnabled,
                $"{_game.CurrentState}, управление {_rover.ControlsEnabled}");
            yield return new WaitForSecondsRealtime(1.2f);
            Capture("08_failed");
            yield return new WaitForSecondsRealtime(1.2f);
            Check("Неудача: платформа запаркована", _cueing.Parked && Mathf.Abs(_cueing.Pitch) < 1.5f && Mathf.Abs(_cueing.Roll) < 1.5f,
                $"pitch={_cueing.Pitch:0.00} roll={_cueing.Roll:0.00}");

            var timeBeforeContinue = _game.TotalTime;
            _input.PressStart();
            yield return WaitUntil(() => _game.CurrentState == GameManager.State.Playing, 6f);
            var lastRelay = _mission.Completed > 0 ? GameObject.Find($"Relay_{_mission.Completed}") : null;
            var nearCheckpoint = lastRelay != null && Vector3.Distance(lastRelay.transform.position, _rover.transform.position) < 30f;
            Check($"Продолжение: с последнего ретранслятора, кислород {_game.ContinueOxygen:0} с, штраф {_game.ContinuePenalty:0} с",
                _game.CurrentState == GameManager.State.Playing && _mission.Completed == completedBeforeFail && nearCheckpoint
                && Mathf.Abs(_game.Oxygen - _game.ContinueOxygen) < 5f && _game.Continues == 1 && _game.TotalTime >= timeBeforeContinue + _game.ContinuePenalty - 1f,
                $"{_game.CurrentState}, починено {_mission.Completed}, у ретранслятора={nearCheckpoint}, O2={_game.Oxygen:0}, " +
                $"продолжений {_game.Continues}, время {GameManager.FormatTime(timeBeforeContinue)}→{GameManager.FormatTime(_game.TotalTime)}");

            // ============================================================ 14. Меню из паузы
            _game.SetPaused(true);
            _game.EnterMenu();
            yield return new WaitForSecondsRealtime(1.5f);
            Check("Меню из паузы: время идёт, платформа на парковке, миссия сброшена",
                _game.CurrentState == GameManager.State.Menu && Time.timeScale == 1f && _cueing.Parked && _mission.Completed == 0 && _game.Canisters.Active.Count == 5,
                $"{_game.CurrentState} timeScale={Time.timeScale} починено={_mission.Completed} баллонов={_game.Canisters.Active.Count}");

            // ============================================================ 15. Победа
            _game.StartGame();
            yield return WaitUntil(() => _game.CurrentState == GameManager.State.Playing, 6f);
            _mission.SetCompleted(_mission.Total);
            Check("Финал: после всех ретрансляторов цель — база", _mission.ReturningHome && _mission.TargetLabel.Contains("БАЗ"), _mission.TargetLabel);
            _rover.Teleport(SurfaceAbove(_mission.BasePosition + Vector3.forward * 3f), Quaternion.identity);
            yield return WaitUntil(() => _game.CurrentState == GameManager.State.Victory, 3f);
            Check("Финал: возвращение на базу → миссия выполнена", _game.CurrentState == GameManager.State.Victory && !_rover.ControlsEnabled,
                $"{_game.CurrentState}, время {GameManager.FormatTime(_game.TotalTime)}, звёзд {_game.Stars}");
            Check("Финал: звёзды и лучшее время сохранены",
                _game.Stars >= 1 && _game.Stars <= 3 && _game.BestTime > 0f && Mathf.Abs(PlayerPrefs.GetFloat(BestTimeKey, -1f) - _game.BestTime) < 0.01f,
                $"звёзд {_game.Stars}, лучшее {GameManager.FormatTime(_game.BestTime)}, в настройках {PlayerPrefs.GetFloat(BestTimeKey, -1f):0.0}");
            yield return new WaitForSecondsRealtime(1.5f);
            Capture("09_victory");
            Check("Финал: платформа запаркована, камера-витрина", _cueing.Parked && _roverCamera.Showcase, $"parked={_cueing.Parked} showcase={_roverCamera.Showcase}");
            yield return new WaitForSecondsRealtime(2f);
            _input.PressStart();
            yield return WaitUntil(() => _game.CurrentState == GameManager.State.Menu, 3f);
            Check("Финал: газ → обратно в меню", _game.CurrentState == GameManager.State.Menu, _game.CurrentState.ToString());

            // ============================================================ 16. Итоги
            Check("Баллоны: подбирались и давали кислород", _collected >= 1 && _oxygenIncreased == _collected, $"подобрано {_collected}, с ростом O2 {_oxygenIncreased}");
            ComfortChecks();
            CommonMonitorChecks();
            var objectsAtEnd = FindObjectsByType<Transform>(FindObjectsSortMode.None).Length;
            Check("Утечки: число объектов стабильно", objectsAtEnd < objectsAtStart + 250, $"было {objectsAtStart}, стало {objectsAtEnd}");
        }

        private bool CanistersTowardTarget(out string info)
        {
            var toTarget = _mission.TargetPosition - _rover.transform.position;
            toTarget.y = 0f;
            var ahead = 0;
            foreach (var c in _game.Canisters.Active)
            {
                if (c == null) continue;
                var toCanister = c.transform.position - _rover.transform.position;
                toCanister.y = 0f;
                if (Vector3.Dot(toCanister.normalized, toTarget.normalized) > 0.5f) ahead++;
            }

            info = $"по пути к цели {ahead} из {_game.Canisters.Active.Count}";
            return ahead >= _game.Canisters.Active.Count - 1;
        }

        private static float FlatDistance(Vector3 a, Vector3 b) => new Vector2(a.x - b.x, a.z - b.z).magnitude;

        private Vector3 SurfaceAbove(Vector3 p)
        {
            p.y = _terrain.WorldHeight(p) + 1.5f;
            return p;
        }

        private void ComfortChecks()
        {
            if (_comfortTime < 5f)
            {
                Log($"Комфорт: мало данных ({_comfortTime:0.0} с) — проверки пропущены");
                return;
            }

            var rmsRate = Mathf.Sqrt(_rateSq / _comfortTime);
            var bigShare = _bigAngleTime / _comfortTime * 100f;
            var bodyRms = Mathf.Sqrt(_bodyRateSq / _comfortTime);
            var heaveRms = Mathf.Sqrt(_heaveSq / _comfortTime);
            Check("Комфорт: платформа движется плавно (средняя скорость < 9.5°/с)", rmsRate < 9.5f,
                $"RMS скорости платформы {rmsRate:0.0}°/с, макс {_maxObservedRate:0.0}°/с, за {_comfortTime:0} с езды");
            Check("Комфорт: у упора (>13°) меньше 10% времени", bigShare < 10f, $"{bigShare:0.0}% времени; макс. тангаж {_maxAbsPitch:0.0}°, крен {_maxAbsRoll:0.0}°");
            Log($"Комфорт (справочно): вращение корпуса RMS {bodyRms:0.0}°/с, вертикальная тряска RMS {heaveRms:0.00} м/с²");
        }

        private void CommonMonitorChecks()
        {
            Check("Платформа: углы не выходили за 15°", _limitViolations == 0 && !_nanSeen,
                $"нарушений {_limitViolations}, NaN={_nanSeen}, макс. тангаж {_maxAbsPitch:0.0}°, крен {_maxAbsRoll:0.0}°");
            Check($"Платформа: скорость ≤ {_cueing.MaxRate:0}°/с", _rateViolations == 0, $"нарушений {_rateViolations}");
            Check("FutuRift: пакеты повторяют cueing", _udpCompareOk > 0 && _udpCompareBad <= _udpCompareOk / 20,
                $"совпало {_udpCompareOk}, расхождений {_udpCompareBad}");
            lock (_udpLock)
            {
                Check("FutuRift: ни одного битого пакета", _udpInvalid == 0, $"всего {_udpPackets}, битых {_udpInvalid}");
            }
            lock (_vestLock)
            {
                Check("Жилет bHaptics: ни одного битого пакета", _vestInvalid == 0,
                    $"всего {_vestPackets}, битых {_vestInvalid}" + (string.IsNullOrEmpty(_vestInvalidSample) ? "" : $", пример: {_vestInvalidSample}"));
            }

            Check("Физика: не проваливался сквозь грунт", _belowGround == 0, $"кадров под грунтом: {_belowGround}");
            Check("Корпус сохраняет вертикаль весь заезд", _maxBodyTilt < 1f, $"максимум {_maxBodyTilt:0.00}°");
            Check("Физика: не уезжал за арену", _outOfArena == 0, $"кадров за краем: {_outOfArena}");
            var fps = _frames / Mathf.Max(0.001f, _frameTime);
            Check("Производительность", Application.isBatchMode || fps > 30f, $"средний FPS {fps:0}");
            Check("Лог: без ошибок и исключений", _errors == 0, $"ошибок {_errors}");
        }

        // LateUpdate с порядком 300 — после MotionCueing (100), в том же кадре и с тем же dt.
        private void LateUpdate()
        {
            if (_game == null || _cueing == null || _rover == null) return;

            var dt = Time.unscaledDeltaTime;
            _frames++;
            _frameTime += dt;

            var pitch = _cueing.Pitch;
            var roll = _cueing.Roll;
            var limitRate = _cueing.MaxRate * 1.05f;
            if (float.IsNaN(pitch) || float.IsNaN(roll)) _nanSeen = true;
            if (Mathf.Abs(pitch) > _cueing.PitchLimit + 0.01f || Mathf.Abs(roll) > _cueing.RollLimit + 0.01f) _limitViolations++;
            if (Mathf.Abs(_cueing.TiltPitch) > _cueing.PitchLimit + 0.01f || Mathf.Abs(_cueing.TiltRoll) > _cueing.RollLimit + 0.01f) _limitViolations++;

            var ratePitch = dt > 0f ? (pitch - _prevPitch) / dt : 0f;
            var rateRoll = dt > 0f ? (roll - _prevRoll) / dt : 0f;
            if (_frames > 2 && (Mathf.Abs(ratePitch) > limitRate || Mathf.Abs(rateRoll) > limitRate)) _rateViolations++;
            _prevPitch = pitch;
            _prevRoll = roll;

            var pos = _rover.transform.position;
            if (_game.CurrentState == GameManager.State.Playing)
            {
                _maxBodyTilt = Mathf.Max(_maxBodyTilt, Vector3.Angle(_rover.transform.up, Vector3.up));
                _distance += Vector3.Distance(pos, _lastPos);
                _maxSpeedKmh = Mathf.Max(_maxSpeedKmh, _rover.SpeedKmh);
                _maxAirTime = Mathf.Max(_maxAirTime, _rover.AirTime);
                _maxAbsPitch = Mathf.Max(_maxAbsPitch, Mathf.Abs(pitch));
                _maxAbsRoll = Mathf.Max(_maxAbsRoll, Mathf.Abs(roll));
                if (pos.y < _terrain.WorldHeight(pos) - 1.5f) _belowGround++;
                if (new Vector2(pos.x, pos.z).magnitude > _terrain.Size * 0.5f) _outOfArena++;

                if (_measureComfort && !_cueing.IsParked && dt > 0f && _frames > 2)
                {
                    _comfortTime += dt;
                    _rateSq += (ratePitch * ratePitch + rateRoll * rateRoll) * dt;
                    _maxObservedRate = Mathf.Max(_maxObservedRate, Mathf.Max(Mathf.Abs(ratePitch), Mathf.Abs(rateRoll)));
                    if (Mathf.Abs(pitch) > 13f || Mathf.Abs(roll) > 13f) _bigAngleTime += dt;
                    var body = _rover.Body.angularVelocity * Mathf.Rad2Deg;
                    _bodyRateSq += body.sqrMagnitude * dt;
                    _heaveSq += _rover.LocalAcceleration.y * _rover.LocalAcceleration.y * dt;
                }
            }

            if (_rover.IsBoosting) _boostSeen = true;
            _lastPos = pos;
            _lastOxygen = _game.Oxygen;

            // Раз в 0.25 с сверяем последний пакет FutuRift с тем, что отдал bridge.
            if (!_suspendCompare && Time.unscaledTime >= _nextCompare && _bridge.FutuRiftActive)
            {
                _nextCompare = Time.unscaledTime + 0.25f;
                lock (_udpLock)
                {
                    if (_udpValid > 0)
                    {
                        var expectedPitch = _bridge.InvertPitch ? -_bridge.SentPitch : _bridge.SentPitch;
                        var expectedRoll = _bridge.InvertRoll ? -_bridge.SentRoll : _bridge.SentRoll;
                        if (Mathf.Abs(_udpPitch - expectedPitch) < 6f && Mathf.Abs(_udpRoll - expectedRoll) < 6f) _udpCompareOk++;
                        else _udpCompareBad++;
                    }
                }
            }
        }

        // =================================================================== FutuRift UDP

        private void StartUdpListener()
        {
            try
            {
                _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, FutuRiftPort));
                _udpRunning = true;
                _udpThread = new Thread(() =>
                {
                    var remote = new IPEndPoint(IPAddress.Any, 0);
                    while (_udpRunning)
                    {
                        try
                        {
                            var bytes = _udp.Receive(ref remote);
                            var valid = TryDecodeFutuRift(bytes, out var p, out var r);
                            lock (_udpLock)
                            {
                                _udpPackets++;
                                if (valid)
                                {
                                    _udpValid++;
                                    _udpPitch = p;
                                    _udpRoll = r;
                                }
                                else
                                {
                                    _udpInvalid++;
                                }
                            }
                        }
                        catch
                        {
                            break;
                        }
                    }
                }) { IsBackground = true };
                _udpThread.Start();
            }
            catch (Exception e)
            {
                Log("UDP-приёмник не запущен: " + e.Message);
            }
        }

        /// <summary>Разбор кадра FutuRiftController: SOM, длина, команда, флаг, pitch, roll, 4 нуля, CRC16, EOM.</summary>
        private static bool TryDecodeFutuRift(byte[] b, out float pitch, out float roll)
        {
            pitch = roll = 0f;
            const byte som = 255, eom = 254, esc = 253;
            if (b.Length < 20 || b[0] != som || b[1] != 33 || b[2] != 12 || b[3] != 3) return false;

            var i = 4;

            byte Next()
            {
                var v = b[i++];
                if (v == esc) v = (byte)(b[i++] + esc);
                return v;
            }

            var p = new byte[4];
            var r = new byte[4];
            for (var k = 0; k < 4; k++) p[k] = Next();
            for (var k = 0; k < 4; k++) r[k] = Next();
            for (var k = 0; k < 4; k++)
            {
                if (b[i++] != 0) return false;
            }

            var crcEnd = i;
            var crcBytes = new[] { Next(), Next() };
            if (b[i] != eom) return false;

            ushort crc = 58005;
            for (var j = 1; j < crcEnd; j++)
            {
                if (b[j] == esc)
                {
                    j++;
                    crc = Crc16(crc, (byte)(b[j] + esc));
                }
                else
                {
                    crc = Crc16(crc, b[j]);
                }
            }

            if (BitConverter.ToUInt16(crcBytes, 0) != crc) return false;

            pitch = BitConverter.ToSingle(p, 0);
            roll = BitConverter.ToSingle(r, 0);
            return !float.IsNaN(pitch) && !float.IsNaN(roll);
        }

        private static ushort Crc16(ushort crc, byte b)
        {
            var num1 = (ushort)(byte.MaxValue & (crc >> 8 ^ b));
            var num2 = (ushort)(num1 ^ (uint)num1 >> 4);
            return (ushort)((crc ^ num2 << 4 ^ num2 >> 3) << 8 ^ (num2 ^ num2 << 5) & byte.MaxValue);
        }

        // =================================================================== bHaptics WebSocket Mock

        private void StartVestMockServer()
        {
            if (_vestServerRunning) return;
            try
            {
                _vestListener = new TcpListener(IPAddress.Loopback, VestPort);
                _vestListener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _vestListener.Start();
                _vestServerRunning = true;
                _vestAcceptThread = new Thread(VestAcceptLoop) { IsBackground = true };
                _vestAcceptThread.Start();
            }
            catch (Exception e)
            {
                Log("Mock-сервер жилета не запущен: " + e.Message);
            }
        }

        private void StopVestMockServer()
        {
            _vestServerRunning = false;
            try { _vestListener?.Stop(); } catch { }
            _vestListener = null;

            lock (_vestLock)
            {
                foreach (var c in _vestClients)
                {
                    try { c.Close(); } catch { }
                }
                _vestClients.Clear();
            }

            try { _vestAcceptThread?.Join(500); } catch { }
            _vestAcceptThread = null;
        }

        private void VestAcceptLoop()
        {
            while (_vestServerRunning)
            {
                TcpClient client;
                try
                {
                    client = _vestListener.AcceptTcpClient();
                }
                catch
                {
                    break;
                }

                lock (_vestLock) _vestClients.Add(client);
                var clientThread = new Thread(() => ServeVestClient(client)) { IsBackground = true };
                clientThread.Start();
            }
        }

        private void ServeVestClient(TcpClient client)
        {
            try
            {
                using (client)
                using (var stream = client.GetStream())
                {
                    if (!TryPerformWsHandshake(stream)) return;

                    var pairedJson = "{\"ConnectedDeviceCount\":1,\"ConnectedPositions\":[\"Vest\"],\"ActiveKeys\":[],\"Status\":{}}";
                    SendWsTextFrame(stream, pairedJson);

                    using var fragStream = new MemoryStream();
                    var fragOpcode = 0;

                    while (_vestServerRunning && client.Connected)
                    {
                        var b0 = stream.ReadByte();
                        var b1 = stream.ReadByte();
                        if (b0 < 0 || b1 < 0) break;

                        var fin = (b0 & 0x80) != 0;
                        var opcode = b0 & 0x0F;
                        var masked = (b1 & 0x80) != 0;
                        long payloadLen = b1 & 0x7F;

                        if (payloadLen == 126)
                        {
                            var ext = ReadExact(stream, 2);
                            if (ext == null) break;
                            payloadLen = (ext[0] << 8) | ext[1];
                        }
                        else if (payloadLen == 127)
                        {
                            var ext = ReadExact(stream, 8);
                            if (ext == null) break;
                            payloadLen = 0;
                            for (var k = 0; k < 8; k++) payloadLen = (payloadLen << 8) | ext[k];
                        }

                        if (payloadLen < 0 || payloadLen > 1024 * 1024) break;

                        byte[] maskKey = null;
                        if (masked)
                        {
                            maskKey = ReadExact(stream, 4);
                            if (maskKey == null) break;
                        }

                        var payload = payloadLen > 0 ? ReadExact(stream, (int)payloadLen) : Array.Empty<byte>();
                        if (payload == null) break;

                        if (masked)
                        {
                            for (var i = 0; i < payload.Length; i++) payload[i] ^= maskKey[i % 4];
                        }

                        if (opcode == 0x8) // Close
                        {
                            try { stream.Write(new byte[] { 0x88, 0x00 }, 0, 2); } catch { }
                            break;
                        }

                        if (opcode == 0x9) // Ping -> Pong
                        {
                            SendWsPong(stream, payload);
                            continue;
                        }

                        if (opcode == 0xA) continue; // Pong

                        if (opcode == 0x1 || opcode == 0x2)
                        {
                            fragStream.SetLength(0);
                            fragOpcode = opcode;
                        }

                        if (payload.Length > 0) fragStream.Write(payload, 0, payload.Length);

                        if (fin && fragOpcode == 0x1)
                        {
                            var msg = Encoding.UTF8.GetString(fragStream.GetBuffer(), 0, (int)fragStream.Length);
                            fragStream.SetLength(0);
                            fragOpcode = 0;
                            ProcessVestJson(msg);
                        }
                    }
                }
            }
            catch
            {
                // Нормально при разрыве или остановке сервера в тесте.
            }
            finally
            {
                lock (_vestLock) _vestClients.Remove(client);
            }
        }

        private static bool TryPerformWsHandshake(NetworkStream stream)
        {
            var sb = new StringBuilder(512);
            var buf = new byte[1];
            while (sb.Length < 8192)
            {
                var n = stream.Read(buf, 0, 1);
                if (n <= 0) return false;
                sb.Append((char)buf[0]);
                if (sb.Length >= 4
                    && sb[sb.Length - 4] == '\r' && sb[sb.Length - 3] == '\n'
                    && sb[sb.Length - 2] == '\r' && sb[sb.Length - 1] == '\n')
                {
                    break;
                }
            }

            var req = sb.ToString();
            string key = null;
            foreach (var rawLine in req.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                const string prefix = "Sec-WebSocket-Key:";
                if (rawLine.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    key = rawLine.Substring(prefix.Length).Trim();
                    break;
                }
            }

            if (string.IsNullOrEmpty(key)) return false;

            using var sha1 = SHA1.Create();
            var acceptBytes = sha1.ComputeHash(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
            var accept = Convert.ToBase64String(acceptBytes);

            var response = "HTTP/1.1 101 Switching Protocols\r\n"
                           + "Upgrade: websocket\r\n"
                           + "Connection: Upgrade\r\n"
                           + "Sec-WebSocket-Accept: " + accept + "\r\n\r\n";
            var respBytes = Encoding.ASCII.GetBytes(response);
            stream.Write(respBytes, 0, respBytes.Length);
            stream.Flush();
            return true;
        }

        private static byte[] ReadExact(Stream stream, int count)
        {
            var buf = new byte[count];
            var offset = 0;
            while (offset < count)
            {
                var n = stream.Read(buf, offset, count - offset);
                if (n <= 0) return null;
                offset += n;
            }
            return buf;
        }

        private static void SendWsTextFrame(Stream stream, string text)
        {
            var payload = Encoding.UTF8.GetBytes(text);
            SendWsFrame(stream, 0x81, payload);
        }

        private static void SendWsPong(Stream stream, byte[] payload) => SendWsFrame(stream, 0x8A, payload ?? Array.Empty<byte>());

        private static void SendWsFrame(Stream stream, byte headerByte, byte[] payload)
        {
            if (payload.Length < 126)
            {
                var frame = new byte[2 + payload.Length];
                frame[0] = headerByte;
                frame[1] = (byte)payload.Length;
                Buffer.BlockCopy(payload, 0, frame, 2, payload.Length);
                stream.Write(frame, 0, frame.Length);
            }
            else
            {
                var frame = new byte[4 + payload.Length];
                frame[0] = headerByte;
                frame[1] = 126;
                frame[2] = (byte)(payload.Length >> 8);
                frame[3] = (byte)(payload.Length & 0xFF);
                Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);
                stream.Write(frame, 0, frame.Length);
            }
            stream.Flush();
        }

        private void ProcessVestJson(string json)
        {
            var valid = ValidateVestPacket(json, out var front, out var back, out var turnOffs, out var maxIntensity, out var reason);
            lock (_vestLock)
            {
                _vestPackets++;
                if (valid)
                {
                    _vestValid++;
                    _vestFrontFrames += front;
                    _vestBackFrames += back;
                    _vestTurnOffs += turnOffs;
                    if (maxIntensity > _vestMaxIntensity) _vestMaxIntensity = maxIntensity;
                }
                else
                {
                    _vestInvalid++;
                    if (string.IsNullOrEmpty(_vestInvalidSample))
                    {
                        var snippet = json != null && json.Length > 260 ? json.Substring(0, 260) + "..." : json;
                        _vestInvalidSample = $"{reason} | len={json?.Length ?? 0} | {snippet}";
                    }
                }
            }
        }

        private static bool ValidateVestPacket(string json, out int frontFrames, out int backFrames, out int turnOffs, out int maxIntensity, out string reason)
        {
            frontFrames = backFrames = turnOffs = maxIntensity = 0;
            reason = "";
            try
            {
                var pos = 0;
                var root = ParseJsonValue(json, ref pos);
                SkipWs(json, ref pos);
                if (pos != json.Length || root is not Dictionary<string, object> obj) { reason = $"root pos={pos}/{json.Length}"; return false; }
                if (!obj.TryGetValue("Register", out var regObj) || regObj is not List<object>) { reason = "missing Register"; return false; }
                if (!obj.TryGetValue("Submit", out var subObj) || subObj is not List<object> submits || submits.Count == 0) { reason = "missing Submit"; return false; }

                foreach (var entryObj in submits)
                {
                    if (entryObj is not Dictionary<string, object> entry) { reason = "entry not dict"; return false; }
                    if (!entry.TryGetValue("type", out var typeObj) || typeObj is not string typeStr) { reason = "entry missing type"; return false; }

                    if (typeStr == "turnOffAll")
                    {
                        turnOffs++;
                        continue;
                    }

                    if (typeStr == "turnOff")
                    {
                        if (!entry.TryGetValue("key", out var kObj) || kObj is not string kStr || kStr.Length == 0) { reason = "turnOff missing key"; return false; }
                        turnOffs++;
                        continue;
                    }

                    if (typeStr != "frame") { reason = "unknown type " + typeStr; return false; }
                    if (!entry.TryGetValue("Frame", out var frameObj) || frameObj is not Dictionary<string, object> frame) { reason = "missing Frame"; return false; }
                    if (!frame.TryGetValue("durationMillis", out var durObj) || !TryAsInt(durObj, out var dur) || dur <= 0) { reason = "bad duration"; return false; }
                    if (!frame.TryGetValue("position", out var posObj) || posObj is not string position) { reason = "missing position"; return false; }
                    if (position != "VestFront" && position != "VestBack") { reason = "bad position " + position; return false; }
                    if (!frame.TryGetValue("dotPoints", out var dotsObj) || dotsObj is not List<object> dots || dots.Count == 0) { reason = "missing dotPoints"; return false; }

                    foreach (var dObj in dots)
                    {
                        if (dObj is not Dictionary<string, object> dot) { reason = "dot not dict"; return false; }
                        if (!dot.TryGetValue("index", out var idxObj) || !TryAsInt(idxObj, out var idx) || idx < 0 || idx > 19) { reason = "bad index"; return false; }
                        if (!dot.TryGetValue("intensity", out var intObj) || !TryAsInt(intObj, out var intensity) || intensity < 0 || intensity > 100) { reason = "bad intensity"; return false; }
                        if (intensity > maxIntensity) maxIntensity = intensity;
                    }

                    if (position == "VestFront") frontFrames++;
                    else backFrames++;
                }

                return true;
            }
            catch (Exception e)
            {
                reason = e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        private static bool TryAsInt(object obj, out int value)
        {
            if (obj is long l && l >= int.MinValue && l <= int.MaxValue)
            {
                value = (int)l;
                return true;
            }
            value = 0;
            return false;
        }

        private static void SkipWs(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }

        private static object ParseJsonValue(string s, ref int i)
        {
            SkipWs(s, ref i);
            if (i >= s.Length) throw new FormatException();
            var c = s[i];
            if (c == '{')
            {
                i++;
                var dict = new Dictionary<string, object>(StringComparer.Ordinal);
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == '}') { i++; return dict; }
                while (true)
                {
                    var key = ParseJsonString(s, ref i);
                    SkipWs(s, ref i);
                    if (i >= s.Length || s[i] != ':') throw new FormatException();
                    i++;
                    dict[key] = ParseJsonValue(s, ref i);
                    SkipWs(s, ref i);
                    if (i >= s.Length) throw new FormatException();
                    if (s[i] == '}') { i++; return dict; }
                    if (s[i] != ',') throw new FormatException();
                    i++;
                }
            }
            if (c == '[')
            {
                i++;
                var list = new List<object>();
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ']') { i++; return list; }
                while (true)
                {
                    list.Add(ParseJsonValue(s, ref i));
                    SkipWs(s, ref i);
                    if (i >= s.Length) throw new FormatException();
                    if (s[i] == ']') { i++; return list; }
                    if (s[i] != ',') throw new FormatException();
                    i++;
                }
            }
            if (c == '"') return ParseJsonString(s, ref i);
            if (c == 't' && s.IndexOf("true", i, StringComparison.Ordinal) == i) { i += 4; return true; }
            if (c == 'f' && s.IndexOf("false", i, StringComparison.Ordinal) == i) { i += 5; return false; }
            if (c == 'n' && s.IndexOf("null", i, StringComparison.Ordinal) == i) { i += 4; return null; }

            var start = i;
            if (s[i] == '-') i++;
            while (i < s.Length && char.IsDigit(s[i])) i++;
            var isFloat = false;
            if (i < s.Length && s[i] == '.')
            {
                isFloat = true;
                i++;
                while (i < s.Length && char.IsDigit(s[i])) i++;
            }
            var numStr = s.Substring(start, i - start);
            if (isFloat) return double.Parse(numStr, System.Globalization.CultureInfo.InvariantCulture);
            return long.Parse(numStr, System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string ParseJsonString(string s, ref int i)
        {
            SkipWs(s, ref i);
            if (i >= s.Length || s[i] != '"') throw new FormatException();
            i++;
            var sb = new StringBuilder();
            while (i < s.Length)
            {
                var c = s[i++];
                if (c == '"') return sb.ToString();
                if (c == '\\')
                {
                    if (i >= s.Length) throw new FormatException();
                    var esc = s[i++];
                    sb.Append(esc switch
                    {
                        '"' => '"',
                        '\\' => '\\',
                        '/' => '/',
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => esc
                    });
                }
                else
                {
                    sb.Append(c);
                }
            }
            throw new FormatException();
        }

        // =================================================================== 2DOF

        private double[] ReadMemoryMap(out string error)
        {
            try
            {
                _mmf ??= MemoryMappedFile.OpenExisting(MotionPlatformBridge.MapName);
                using var accessor = _mmf.CreateViewAccessor();
                var values = new double[6];
                accessor.ReadArray(0, values, 0, 6);
                error = null;
                return values;
            }
            catch (Exception e)
            {
                error = e.GetType().Name + ": " + e.Message;
                return null;
            }
        }

        private static string Format(double[] v) =>
            $"[{v[0]:0.00}; {v[1]:0.00}; {v[2]:0.00}; {v[3]:0.00}; {v[4]:0.00}; {v[5]:0.00}]";

        // =================================================================== утилиты

        private static IEnumerator WaitUntil(Func<bool> condition, float timeout)
        {
            var end = Time.realtimeSinceStartup + timeout;
            while (!condition() && Time.realtimeSinceStartup < end) yield return null;
        }

        private void Check(string name, bool ok, string detail)
        {
            if (ok) _passed++;
            else _failed++;
            Log($"{(ok ? "PASS" : "FAIL")}  {name}" + (string.IsNullOrEmpty(detail) ? "" : $"  ({detail})"));
        }

        private void Capture(string name)
        {
            var file = Path.Combine(_outDir, name + ".png");
            if (!Application.isBatchMode)
            {
                ScreenCapture.CaptureScreenshot(file);
                return;
            }

            if (_camera == null) return;
            var rt = new RenderTexture(1280, 720, 24);
            _camera.targetTexture = rt;
            _camera.Render();
            _camera.targetTexture = null;
            RenderTexture.active = rt;
            var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            tex.Apply();
            RenderTexture.active = null;
            File.WriteAllBytes(file, tex.EncodeToPNG());
            Destroy(tex);
            rt.Release();
            Destroy(rt);
        }

        private void Finish()
        {
            var pass = _failed == 0;
            Log($"ИТОГ seed={_seed}: {_passed} PASS, {_failed} FAIL");
            Log(pass ? "AUTOTEST PASS" : "AUTOTEST FAIL");

            // Рекорды и вид камеры игрока не должны меняться от автотеста.
            Restore(BestTimeKey, _originalBestTime, v => PlayerPrefs.SetFloat(BestTimeKey, v));
            if (_originalBestStars < 0) PlayerPrefs.DeleteKey(BestStarsKey);
            else PlayerPrefs.SetInt(BestStarsKey, _originalBestStars);
            if (_originalCamera < 0) PlayerPrefs.DeleteKey(CameraKey);
            else PlayerPrefs.SetInt(CameraKey, _originalCamera);
            if (_originalVestEnabled < 0) PlayerPrefs.DeleteKey(VestEnabledKey);
            else PlayerPrefs.SetInt(VestEnabledKey, _originalVestEnabled);
            Restore(VestIntensityKey, _originalVestIntensity, v => PlayerPrefs.SetFloat(VestIntensityKey, v));
            PlayerPrefs.Save();

            _udpRunning = false;
            _udp?.Close();
            StopVestMockServer();
            Time.timeScale = 1f;
            Application.Quit(pass ? 0 : 1);
        }

        private static void Restore(string key, float original, Action<float> set)
        {
            if (original < 0f) PlayerPrefs.DeleteKey(key);
            else set(original);
        }

        private string LogPath => Path.Combine(_outDir, "autotest.log");

        private void OnLog(string condition, string stackTrace, LogType type)
        {
            if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;
            _errors++;
            File.AppendAllText(LogPath, $"[{type}] {condition}\n{stackTrace}\n");
        }

        private void Log(string message)
        {
            Debug.Log("[AutoTest] " + message);
            File.AppendAllText(LogPath, message + "\n");
        }

        private void OnDestroy()
        {
            _mmf?.Dispose();
            Application.logMessageReceived -= OnLog;
            _udpRunning = false;
            _udp?.Close();
            StopVestMockServer();
        }
    }
}
