using System;
using System.Threading;
using _2DOF;
using Futurift;
using Futurift.DataSenders;
using Futurift.Options;
using UnityEngine;

namespace LunarRally
{
    /// <summary>
    /// Отправляет движение на мехатронную платформу сразу через оба плагина:
    /// • 2DOF — общая память «2DOFMemoryDataGrabber» (SendingData / ObjectTelemetryData);
    /// • FutuRift — UDP или COM-порт (FutuRiftController).
    /// При паузе, в меню и при выходе платформа получает ноль.
    /// </summary>
    [DefaultExecutionOrder(200)]
    public class MotionPlatformBridge : MonoBehaviour
    {
        public enum Transport
        {
            Udp,
            ComPort
        }

        /// <summary>Что именно кладём в углы телеметрии 2DOF.</summary>
        public enum TwoDofMode
        {
            /// <summary>Готовые углы motion cueing (наклон + перегрузки + удары, ≤ 15°), курс и скорость = 0.</summary>
            Cued,

            /// <summary>Сглаженный наклон поверхности (≤ 15°) + локальная скорость машины — если перегрузки считает софт платформы.</summary>
            TiltOnly,

            /// <summary>Сырые углы поверхности и мировая скорость, как в CarTelemetryHandler из документации плагина.</summary>
            RawSample
        }

        [SerializeField] private MotionCueing cueing;
        [SerializeField] private RoverController rover;

        [Header("2DOF (Memory Data Grabber)")]
        [SerializeField] private bool twoDofEnabled = true;
        [SerializeField] private TwoDofMode twoDofMode = TwoDofMode.Cued;
        [SerializeField] private bool invertTwoDofPitch;
        [SerializeField] private bool invertTwoDofRoll;

        [Header("FutuRift")]
        [SerializeField] private bool futuRiftEnabled = true;
        [SerializeField] private Transport futuRiftTransport = Transport.Udp;
        [SerializeField] private UdpOptions udp = new();
        [SerializeField] private ComPortOptions comPort = new();
        [SerializeField] private FutuRiftOptions futuRiftOptions = new() { interval = 50 };
        [SerializeField] private bool invertFutuRiftPitch;
        [SerializeField] private bool invertFutuRiftRoll;

        public bool FutuRiftActive => _futuRift != null;
        public bool TwoDofActive => _twoDof != null;
        public string FutuRiftStatus { get; private set; } = "выключен";
        public string TwoDofStatus { get; private set; } = "выключен";

        /// <summary>Режим данных 2DOF (меняется на лету, F5).</summary>
        public TwoDofMode Mode
        {
            get => twoDofMode;
            set => twoDofMode = value;
        }

        /// <summary>Общая инверсия осей поверх настроек из инспектора (F3/F4).</summary>
        public bool InvertPitch { get; set; }

        public bool InvertRoll { get; set; }

        /// <summary>Что ушло на платформу после motion cueing (FutuRift и режим Cued).</summary>
        public float SentPitch { get; private set; }

        public float SentRoll { get; private set; }

        /// <summary>Что реально записано в телеметрию 2DOF в текущем режиме.</summary>
        public Vector3 TwoDofAngles { get; private set; }
        public Vector3 TwoDofVelocity { get; private set; }

        private FutuRiftController _futuRift;
        private SendingData _twoDof;
        private bool _shutdown = true;

        internal static readonly bool TestRun = Array.Exists(Environment.GetCommandLineArgs(), a => a == "-autotest" || a == "-autotestMission");
        internal const int TestPort = 42665;
        internal static readonly string MapName = TestRun
            ? "LunarRallyTest_" + System.Diagnostics.Process.GetCurrentProcess().Id
            : "2DOFMemoryDataGrabber";

        private void OnEnable()
        {
            _shutdown = false;
            StartFutuRift();
            StartTwoDof();
        }

        private void StartFutuRift()
        {
            if (!futuRiftEnabled)
            {
                FutuRiftStatus = "выключен";
                return;
            }

            try
            {
                IDataSender sender = futuRiftTransport == Transport.Udp
                    ? new UdpPortSender(TestRun ? new UdpOptions { ip = "127.0.0.1", port = TestPort } : udp)
                    : new ComPortSender(comPort);

                _futuRift = new FutuRiftController(sender, futuRiftOptions);
                _futuRift.Start();

                FutuRiftStatus = futuRiftTransport == Transport.Udp
                    ? $"UDP {udp.ip}:{udp.port}"
                    : $"COM{comPort.comPort}";
            }
            catch (Exception e)
            {
                _futuRift = null;
                FutuRiftStatus = "ошибка: " + e.Message;
                Debug.LogWarning($"[FutuRift] Не удалось запустить: {e.Message}");
            }
        }

        private void StartTwoDof()
        {
            if (!twoDofEnabled)
            {
                TwoDofStatus = "выключен";
                return;
            }

            try
            {
                _twoDof = new SendingData(MapName);
                _twoDof.SendingStart();
                TwoDofStatus = "общая память, 50 Гц";
            }
            catch (Exception e)
            {
                _twoDof = null;
                TwoDofStatus = "ошибка: " + e.Message;
                Debug.LogWarning($"[2DOF] Не удалось запустить: {e.Message}");
            }
        }

        private void Update()
        {
            if (cueing == null) return;

            SentPitch = cueing.Pitch;
            SentRoll = cueing.Roll;

            if (_futuRift != null)
            {
                _futuRift.Pitch = invertFutuRiftPitch ^ InvertPitch ? -SentPitch : SentPitch;
                _futuRift.Roll = invertFutuRiftRoll ^ InvertRoll ? -SentRoll : SentRoll;
            }

            Vector3 angles;
            var velocity = Vector3.zero;
            switch (twoDofMode)
            {
                case TwoDofMode.TiltOnly:
                    angles = new Vector3(cueing.TiltPitch, 0f, cueing.TiltRoll);
                    if (rover != null && rover.Body != null)
                        velocity = rover.transform.InverseTransformDirection(rover.Body.linearVelocity) * cueing.ParkBlend;
                    break;
                case TwoDofMode.RawSample:
                    angles = cueing.RawAngles;
                    if (rover != null && rover.Body != null)
                        velocity = rover.Body.linearVelocity * cueing.ParkBlend;
                    break;
                default:
                    // В режиме Cued софт платформы должен просто повторять углы тангажа/крена.
                    // Курс и мировую скорость обнуляем, чтобы каналы Sway/Surge не кренили кресло при езде на восток/запад.
                    angles = new Vector3(SentPitch, 0f, SentRoll);
                    break;
            }

            if (invertTwoDofPitch ^ InvertPitch) angles.x = -angles.x;
            if (invertTwoDofRoll ^ InvertRoll) angles.z = -angles.z;
            if (Mathf.Abs(angles.x) < 0.02f) angles.x = 0f;
            if (Mathf.Abs(angles.z) < 0.02f) angles.z = 0f;
            TwoDofAngles = angles;
            TwoDofVelocity = velocity;

            if (_twoDof == null) return;

            var data = _twoDof.ObjectTelemetryData;
            data.Angles = angles;
            data.Velocity = velocity;
        }

        private void OnApplicationQuit() => Shutdown();

        private void OnDisable() => Shutdown();

        /// <summary>Вернуть платформу в ноль и остановить отправку.</summary>
        private void Shutdown()
        {
            if (_shutdown) return;
            _shutdown = true;

            var wait = 0;

            if (_futuRift != null)
            {
                _futuRift.Pitch = 0f;
                _futuRift.Roll = 0f;
                wait = Mathf.Max(wait, (int)futuRiftOptions.interval * 2 + 10);
            }

            if (_twoDof != null)
            {
                _twoDof.ObjectTelemetryData.Reset();
                wait = Mathf.Max(wait, SendingData.WAIT_TIME * 3);
            }

            // Даём фоновым потокам плагинов отправить «ноль» хотя бы пару раз.
            if (wait > 0) Thread.Sleep(wait);

            try
            {
                _futuRift?.Stop();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[FutuRift] Остановка: {e.Message}");
            }

            try
            {
                _twoDof?.SendingStop();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[2DOF] Остановка: {e.Message}");
            }

            _futuRift = null;
            _twoDof = null;
            TwoDofAngles = Vector3.zero;
            TwoDofVelocity = Vector3.zero;
        }
    }
}
