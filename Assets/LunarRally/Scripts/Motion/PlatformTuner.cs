using UnityEngine;
using UnityEngine.InputSystem;

namespace LunarRally
{
    /// <summary>
    /// Настройка платформы и жилета на месте, с клавиатуры оператора, без пересборки:
    /// F1 — панель оператора, F2 — вкл/выкл жилет, F3/F4 — инверсия тангажа/крена,
    /// F5 — режим данных 2DOF, F6/F7 — сила платформы, F11/F12 — сила жилета,
    /// F8 — аварийная остановка платформы и жилета, F10 — сброс настроек.
    /// В меню и на паузе I/K/J/L наклоняют платформу вручную, V — тест жилета (грудь → спина).
    /// Настройки запоминаются между запусками.
    /// </summary>
    public class PlatformTuner : MonoBehaviour
    {
        [SerializeField] private MotionCueing cueing;
        [SerializeField] private MotionPlatformBridge bridge;
        [SerializeField] private HapticVestController vest;
        [SerializeField] private GameManager game;

        [Tooltip("Угол ручного теста осей, градусы")]
        [SerializeField, Range(1f, 15f)] private float testAngle = 12f;

        [Tooltip("Запоминать настройки между запусками (PlayerPrefs)")]
        [SerializeField] private bool rememberSettings = true;

        // v4: после усиления наклонов и сброса VR-настроек сбрасываем старые сохранённые PlayerPrefs.
        private const string Prefix = "LunarRally2DOF.Platform.v4.";
        private static readonly Color Info = new(0.8f, 0.9f, 1f);
        private static readonly Color Alert = new(1f, 0.45f, 0.3f);

        /// <summary>Показывать ли панель оператора (F1). По умолчанию скрыта — игроку она не нужна.</summary>
        public bool PanelVisible { get; set; }

        /// <summary>Сейчас идёт ручной тест осей.</summary>
        public bool AxisTestActive { get; private set; }

        private float _defaultIntensity;
        private float _defaultVestIntensity;
        private MotionPlatformBridge.TwoDofMode _defaultMode;

        public static string ModeName(MotionPlatformBridge.TwoDofMode mode) => mode switch
        {
            MotionPlatformBridge.TwoDofMode.TiltOnly => "наклон + скорость",
            MotionPlatformBridge.TwoDofMode.RawSample => "как в примере плагина",
            _ => "с перегрузками"
        };

        private void Start()
        {
            _defaultIntensity = cueing.intensity;
            _defaultVestIntensity = vest != null ? vest.Intensity : 0.85f;
            _defaultMode = bridge.Mode;
            if (!rememberSettings) return;

            cueing.intensity = Mathf.Clamp(PlayerPrefs.GetFloat(Prefix + "Intensity", cueing.intensity), 0f, 1.5f);
            bridge.Mode = (MotionPlatformBridge.TwoDofMode)Mathf.Clamp(PlayerPrefs.GetInt(Prefix + "Mode", (int)bridge.Mode), 0, 2);
            bridge.InvertPitch = PlayerPrefs.GetInt(Prefix + "InvertPitch", 0) == 1;
            bridge.InvertRoll = PlayerPrefs.GetInt(Prefix + "InvertRoll", 0) == 1;
            PanelVisible = PlayerPrefs.GetInt(Prefix + "Panel", 0) == 1;
            if (vest != null)
            {
                vest.VestEnabled = PlayerPrefs.GetInt(Prefix + "VestEnabled", vest.VestEnabled ? 1 : 0) == 1;
                vest.Intensity = Mathf.Clamp(PlayerPrefs.GetFloat(Prefix + "VestIntensity", vest.Intensity), 0f, 1.5f);
            }
        }

        private void Update()
        {
            var kb = Keyboard.current;
            if (kb == null) return;

            if (kb.f1Key.wasPressedThisFrame)
            {
                PanelVisible = !PanelVisible;
                Changed(PanelVisible ? "Панель оператора: F1 — скрыть" : "Панель оператора скрыта");
            }

            if (kb.f2Key.wasPressedThisFrame && vest != null)
            {
                vest.VestEnabled = !vest.VestEnabled;
                Changed($"Жилет: {(vest.VestEnabled ? "ВКЛ" : "выкл")}");
            }

            if (kb.f3Key.wasPressedThisFrame)
            {
                bridge.InvertPitch = !bridge.InvertPitch;
                Changed($"Инверсия тангажа: {(bridge.InvertPitch ? "ВКЛ" : "выкл")}");
            }

            if (kb.f4Key.wasPressedThisFrame)
            {
                bridge.InvertRoll = !bridge.InvertRoll;
                Changed($"Инверсия крена: {(bridge.InvertRoll ? "ВКЛ" : "выкл")}");
            }

            if (kb.f5Key.wasPressedThisFrame)
            {
                bridge.Mode = (MotionPlatformBridge.TwoDofMode)(((int)bridge.Mode + 1) % 3);
                Changed($"Данные 2DOF: {ModeName(bridge.Mode)}");
            }

            if (kb.f6Key.wasPressedThisFrame) SetIntensity(cueing.intensity - 0.1f);
            if (kb.f7Key.wasPressedThisFrame) SetIntensity(cueing.intensity + 0.1f);
            if (kb.f11Key.wasPressedThisFrame && vest != null) SetVestIntensity(vest.Intensity - 0.1f);
            if (kb.f12Key.wasPressedThisFrame && vest != null) SetVestIntensity(vest.Intensity + 0.1f);

            if (kb.f8Key.wasPressedThisFrame)
            {
                cueing.EmergencyHold = !cueing.EmergencyHold;
                if (cueing.EmergencyHold) vest?.StopAllImmediate();
                game.ShowToast(cueing.EmergencyHold ? "ПЛАТФОРМА ОСТАНОВЛЕНА (F8 — вернуть)" : "Платформа снова работает",
                    cueing.EmergencyHold ? Alert : Info);
            }

            if (kb.f10Key.wasPressedThisFrame)
            {
                cueing.intensity = _defaultIntensity;
                bridge.Mode = _defaultMode;
                bridge.InvertPitch = false;
                bridge.InvertRoll = false;
                if (vest != null)
                {
                    vest.VestEnabled = true;
                    vest.Intensity = _defaultVestIntensity;
                }
                PanelVisible = false;
                Changed("Настройки платформы и жилета сброшены");
            }

            // Ручной тест осей и жилета — только когда игра сама держит платформу в нуле.
            var test = Vector2.zero;
            if (cueing.Parked && !cueing.EmergencyHold)
            {
                if (kb.iKey.isPressed) test.x += testAngle;
                if (kb.kKey.isPressed) test.x -= testAngle;
                if (kb.jKey.isPressed) test.y += testAngle;
                if (kb.lKey.isPressed) test.y -= testAngle;
                if (kb.vKey.wasPressedThisFrame && vest != null)
                {
                    vest.TriggerTestWave();
                    game.ShowToast("Тест жилета: грудь → спина", Info);
                }
            }

            AxisTestActive = test != Vector2.zero;
            cueing.ManualTest = test;
        }

        private void SetIntensity(float value)
        {
            cueing.intensity = Mathf.Clamp(Mathf.Round(value * 10f) / 10f, 0f, 1.5f);
            Changed($"Сила платформы: {cueing.intensity * 100f:0}%");
        }

        private void SetVestIntensity(float value)
        {
            if (vest == null) return;
            vest.Intensity = Mathf.Clamp(Mathf.Round(value * 10f) / 10f, 0f, 1.5f);
            Changed($"Сила жилета: {vest.Intensity * 100f:0}%");
        }

        private void Changed(string message)
        {
            game.ShowToast(message, Info);
            if (!rememberSettings) return;

            PlayerPrefs.SetFloat(Prefix + "Intensity", cueing.intensity);
            PlayerPrefs.SetInt(Prefix + "Mode", (int)bridge.Mode);
            PlayerPrefs.SetInt(Prefix + "InvertPitch", bridge.InvertPitch ? 1 : 0);
            PlayerPrefs.SetInt(Prefix + "InvertRoll", bridge.InvertRoll ? 1 : 0);
            PlayerPrefs.SetInt(Prefix + "Panel", PanelVisible ? 1 : 0);
            if (vest != null)
            {
                PlayerPrefs.SetInt(Prefix + "VestEnabled", vest.VestEnabled ? 1 : 0);
                PlayerPrefs.SetFloat(Prefix + "VestIntensity", vest.Intensity);
            }
            PlayerPrefs.Save();
        }

        private void OnDisable()
        {
            if (cueing != null) cueing.ManualTest = Vector2.zero;
        }
    }
}
