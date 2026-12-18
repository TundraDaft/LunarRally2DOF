using UnityEngine;

namespace LunarRally
{
    /// <summary>
    /// Минимальный HUD на IMGUI. Во время езды — только цель (стрелка, расстояние, прогресс),
    /// кислород и скорость. Всё остальное — короткими сообщениями по центру.
    /// Панель оператора платформы спрятана и открывается по F1.
    /// </summary>
    public class GameHud : MonoBehaviour
    {
        [SerializeField] private GameManager game;
        [SerializeField] private MissionDirector mission;
        [SerializeField] private MotionCueing cueing;
        [SerializeField] private MotionPlatformBridge platform;
        [SerializeField] private PlatformTuner tuner;
        [SerializeField] private WheelForceFeedback forceFeedback;
        [SerializeField] private HapticVestController vest;
        [SerializeField] private VrSessionManager vr;
        [SerializeField] private Camera viewCamera;

        private const float ReferenceHeight = 1080f;
        private const float MaxHudWidth = 2300f;

        private static readonly Color Cyan = new(0.45f, 0.95f, 1f);
        private static readonly Color Gold = new(1f, 0.8f, 0.3f);
        private static readonly Color Orange = new(1f, 0.62f, 0.2f);
        private static readonly Color Danger = new(1f, 0.32f, 0.27f);
        private static readonly Color Ok = new(0.45f, 1f, 0.55f);
        private static readonly Color Muted = new(0.72f, 0.76f, 0.82f);
        private static readonly Color Panel = new(0.02f, 0.03f, 0.06f, 0.55f);

        private float _scale, _width, _left, _right, _center;
        private GUIStyle _huge, _big, _medium, _small, _tiny;
        private Texture2D _arrow, _star, _dot;

        private void Awake()
        {
            _arrow = BuildArrow(64);
            _star = BuildStar(64);
            _dot = BuildDot(32);
        }

        private void OnGUI()
        {
            if (game == null) return;
            EnsureStyles();

            _scale = Screen.height / ReferenceHeight;
            _width = Screen.width / _scale;
            _left = Mathf.Max(0f, (_width - MaxHudWidth) * 0.5f);
            _right = _width - _left;
            _center = _width * 0.5f;
            GUI.matrix = Matrix4x4.Scale(new Vector3(_scale, _scale, 1f));

            switch (game.CurrentState)
            {
                case GameManager.State.Menu:
                    DrawMenu();
                    break;
                case GameManager.State.Countdown:
                    DrawCountdown();
                    break;
                case GameManager.State.Playing:
                    DrawDriving();
                    break;
                case GameManager.State.Paused:
                    DrawPause();
                    break;
                case GameManager.State.Failed:
                    DrawFailed();
                    break;
                case GameManager.State.Victory:
                    DrawVictory();
                    break;
            }

            if (tuner != null && tuner.PanelVisible) DrawOperatorPanel();

            if (cueing != null && cueing.EmergencyHold)
            {
                var r = new Rect(_center - 420f, ReferenceHeight - 140f, 840f, 50f);
                Fill(r, new Color(0.6f, 0.05f, 0.05f, 0.85f));
                Text(r, "ПЛАТФОРМА ОСТАНОВЛЕНА  ·  F8 — вернуть", _medium, Color.white, TextAnchor.MiddleCenter);
            }

            GUI.matrix = Matrix4x4.identity;
        }

        // ================================================================ езда

        private void DrawDriving()
        {
            DrawObjective();
            if (mission.InZone && !mission.ReturningHome) DrawRepair();
            else DrawToasts(110f);
        }

        private void DrawObjective()
        {
            if (mission == null) return;

            // Строка цели со стрелкой.
            const float width = 478f;
            var panel = new Rect(_center - width * 0.5f, 20f, width, 72f);
            Fill(panel, Panel);
            var label = mission.ReturningHome ? "База «Заря»" : $"Ретранслятор {mission.Completed + 1}/{mission.Total}";
            DrawArrow(new Vector2(panel.x + 29f, panel.y + 26f), mission.TargetPosition, Orange);
            Text(new Rect(panel.x + 56f, panel.y + 5f, 310f, 40f), label, _medium, Color.white, TextAnchor.MiddleLeft);
            Text(new Rect(panel.xMax - 114f, panel.y + 5f, 98f, 40f), $"{mission.DistanceToTarget:0} м", _small, Color.white, TextAnchor.MiddleRight);
            var oxygen = game.Oxygen;
            var color = oxygen <= 25f ? Orange : Cyan;
            Bar(new Rect(panel.x + 16f, panel.y + 53f, 292f, 5f), oxygen / game.MaxOxygen, color);
            Text(new Rect(panel.xMax - 163f, panel.y + 39f, 147f, 30f), $"O₂   {Mathf.CeilToInt(oxygen)} с", _tiny, color, TextAnchor.MiddleRight);
        }

        private void DrawArrow(Vector2 center, Vector3 target, Color color)
        {
            if (viewCamera == null) return;

            var toTarget = target - viewCamera.transform.position;
            var local = viewCamera.transform.InverseTransformDirection(toTarget);
            var angle = Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg;

            const float size = 36f;
            var matrix = GUI.matrix;
            GUIUtility.RotateAroundPivot(angle, center);
            Icon(new Rect(center.x - size * 0.5f, center.y - size * 0.5f, size, size), _arrow, color);
            GUI.matrix = matrix;
        }

        private void DrawRepair()
        {
            if (mission == null || !mission.InZone || mission.ReturningHome) return;

            var y = 110f;
            if (mission.TooFastToRepair)
            {
                Text(new Rect(0f, y, _width, 40f), "Остановись, чтобы начать ремонт", _medium, Orange, TextAnchor.MiddleCenter);
                return;
            }

            Text(new Rect(0f, y - 6f, _width, 36f), "РЕМОНТ", _small, Ok, TextAnchor.MiddleCenter);
            Bar(new Rect(_center - 170f, y + 34f, 340f, 10f), mission.RepairProgress, Ok);
        }

        private void DrawToasts(float top)
        {
            var toasts = game.Toasts;
            if (toasts.Count > 0)
            {
                var t = toasts[toasts.Count - 1];
                var age = Time.unscaledTime - t.Time;
                var alpha = Mathf.Clamp01(3.5f - age) * Mathf.Clamp01(age * 6f);
                var c = t.Color;
                c.a *= alpha;
                Text(new Rect(0f, top, _width, 38f), t.Text, _medium, c, TextAnchor.MiddleCenter);
            }
        }

        private void DrawCountdown()
        {
            var left = Mathf.CeilToInt(game.CountdownLeft);
            if (left <= 0) return;
            Text(new Rect(0f, 380f, _width, 140f), left.ToString(), _huge, Color.white, TextAnchor.MiddleCenter);
        }

        // ================================================================ экраны

        private void DrawMenu()
        {
            Fill(new Rect(0f, 0f, _width, ReferenceHeight), new Color(0.035f, 0.045f, 0.055f, 0.22f));
            var x = _left + Mathf.Min(112f, _width * 0.065f);
            var width = Mathf.Min(710f, _width - x * 2f);
            Text(new Rect(x, 72f, width, 112f), "Лунный рейс", _huge, Color.white, TextAnchor.MiddleLeft);
            Text(new Rect(x, 190f, width, 100f),
                "«Заря» потеряла связь. Восстанови восемь ретрансляторов и вернись на базу, пока есть кислород.",
                _medium, Color.white, TextAnchor.UpperLeft, true);
            Text(new Rect(x, 318f, width, 58f), "Газ или Enter — в путь", _medium, new Color(1f, 0.82f, 0.57f), TextAnchor.MiddleLeft);

            if (game.BestTime > 0f)
            {
                Text(new Rect(x, 414f, width, 40f), $"Лучший рейс   {GameManager.FormatTime(game.BestTime)}", _small, Muted, TextAnchor.MiddleLeft);
                DrawStars(new Vector2(x + 54f, 478f), game.BestStars, 26f);
            }

            Text(new Rect(x, ReferenceHeight - 76f, _width - x, 36f),
                "Esc / Options — пауза     ·     F1 — оператор", _small, Muted, TextAnchor.MiddleLeft);
        }

        private void DrawPause()
        {
            Fill(new Rect(0f, 0f, _width, ReferenceHeight), new Color(0f, 0f, 0f, 0.5f));
            Text(new Rect(0f, 360f, _width, 120f), "ПАУЗА", _huge, Color.white, TextAnchor.MiddleCenter);
            Text(new Rect(0f, 480f, _width, 40f),
                $"Ретрансляторов {mission.Completed} / {mission.Total}   ·   время {GameManager.FormatTime(game.TotalTime)}",
                _medium, Muted, TextAnchor.MiddleCenter);
            Text(new Rect(0f, 560f, _width, 34f), "Options / Enter — продолжить   ·   M — меню   ·   Q — выход", _small, Muted, TextAnchor.MiddleCenter);
        }

        private void DrawFailed()
        {
            Fill(new Rect(0f, 0f, _width, ReferenceHeight), new Color(0.08f, 0f, 0f, 0.5f));
            Text(new Rect(0f, 300f, _width, 120f), "КИСЛОРОД КОНЧИЛСЯ", _huge, Danger, TextAnchor.MiddleCenter);
            Text(new Rect(0f, 430f, _width, 40f), $"Починено ретрансляторов: {mission.Completed} из {mission.Total}", _medium, Muted, TextAnchor.MiddleCenter);

            var from = mission.Completed == 0 ? "с базы" : $"с ретранслятора {mission.Completed}";
            Text(new Rect(0f, 520f, _width, 50f), $"Газ или Enter — продолжить {from}", _big, Color.white, TextAnchor.MiddleCenter);

            Text(new Rect(0f, 580f, _width, 34f), $"штраф +{game.ContinuePenalty:0} с к времени миссии   ·   M — меню", _small, Muted, TextAnchor.MiddleCenter);
        }

        private void DrawVictory()
        {
            Fill(new Rect(0f, 0f, _width, ReferenceHeight), new Color(0f, 0.03f, 0.02f, 0.5f));
            Text(new Rect(0f, 200f, _width, 110f), "МИССИЯ ВЫПОЛНЕНА", _huge, Ok, TextAnchor.MiddleCenter);
            DrawStars(new Vector2(_center, 360f), game.Stars, 64f);
            Text(new Rect(0f, 410f, _width, 70f), GameManager.FormatTime(game.TotalTime), _big, Color.white, TextAnchor.MiddleCenter);

            var details = $"баллонов {game.CanistersCollected}   ·   попаданий метеоритов {game.MeteorHits}";
            if (game.PenaltyTime > 0f) details = $"штраф {GameManager.FormatTime(game.PenaltyTime)}   ·   " + details;
            Text(new Rect(0f, 485f, _width, 34f), details, _small, Muted, TextAnchor.MiddleCenter);

            Text(new Rect(0f, 530f, _width, 36f),
                game.NewRecord ? "НОВЫЙ РЕКОРД!" : $"лучшее время {GameManager.FormatTime(game.BestTime)}",
                _medium, Gold, TextAnchor.MiddleCenter);

            Text(new Rect(0f, 590f, _width, 30f),
                $"3 звезды — быстрее {GameManager.FormatTime(game.ThreeStarsTime)}, 2 звезды — быстрее {GameManager.FormatTime(game.TwoStarsTime)}",
                _tiny, Muted, TextAnchor.MiddleCenter);
            Text(new Rect(0f, 660f, _width, 34f), "Enter — в меню", _small, Color.white, TextAnchor.MiddleCenter);
        }

        private void DrawStars(Vector2 center, int count, float size)
        {
            for (var i = 0; i < 3; i++)
            {
                var x = center.x + (i - 1) * size * 1.25f - size * 0.5f;
                Icon(new Rect(x, center.y - size * 0.5f, size, size), _star, i < count ? Gold : new Color(1f, 1f, 1f, 0.18f));
            }
        }

        // ================================================================ оператор (F1)

        private void DrawOperatorPanel()
        {
            const float w = 520f, h = 536f;
            var r = new Rect(_right - w - 24f, ReferenceHeight - h - 24f, w, h);
            Fill(r, new Color(0.02f, 0.03f, 0.06f, 0.82f));

            var parked = cueing != null && cueing.IsParked;
            var testing = tuner != null && tuner.AxisTestActive;
            var vestTesting = vest != null && vest.TestWaveActive;
            var title = cueing != null && cueing.EmergencyHold ? "ОПЕРАТОР · платформа остановлена"
                : testing ? "ОПЕРАТОР · тест осей"
                : vestTesting ? "ОПЕРАТОР · тест жилета"
                : parked ? "ОПЕРАТОР · платформа в нуле" : "ОПЕРАТОР";
            Text(new Rect(r.x + 18f, r.y + 8f, w - 36f, 30f), title, _small, testing || vestTesting ? Gold : Muted, TextAnchor.MiddleLeft);

            var sent = platform != null ? platform.TwoDofAngles : Vector3.zero;
            DrawAxisGauge(new Vector2(r.x + 135f, r.y + 110f), Mathf.Clamp(sent.x, -45f, 45f), "Тангаж");
            DrawAxisGauge(new Vector2(r.x + w - 135f, r.y + 110f), Mathf.Clamp(-sent.z, -45f, 45f), "Крен");
            Text(new Rect(r.x + 40f, r.y + 156f, 190f, 26f), $"{sent.x:+0.0;-0.0;0.0}°", _small, Color.white, TextAnchor.MiddleCenter);
            Text(new Rect(r.x + w - 230f, r.y + 156f, 190f, 26f), $"{sent.z:+0.0;-0.0;0.0}°", _small, Color.white, TextAnchor.MiddleCenter);

            var y = r.y + 188f;
            if (platform != null && cueing != null)
            {
                var invert = platform.InvertPitch || platform.InvertRoll
                    ? "  · инв. " + (platform.InvertPitch ? "тангаж " : "") + (platform.InvertRoll ? "крен" : "")
                    : "";
                Text(new Rect(r.x + 20f, y, w - 40f, 26f), $"Данные: {PlatformTuner.ModeName(platform.Mode)}  ·  сила {cueing.intensity * 100f:0}%{invert}",
                    _tiny, Cyan, TextAnchor.MiddleLeft);
                y += 28f;
                var twoDofLine = platform.TwoDofActive
                    ? (platform.Mode == MotionPlatformBridge.TwoDofMode.Cued
                        ? $"{platform.TwoDofStatus} · P{sent.x:+0.0;-0.0;0.0} R{sent.z:+0.0;-0.0;0.0}"
                        : $"{platform.TwoDofStatus} · V({platform.TwoDofVelocity.x:0.0},{platform.TwoDofVelocity.z:0.0})")
                    : platform.TwoDofStatus;
                StatusLine(ref y, r.x, "2DOF", twoDofLine, platform.TwoDofActive);
                StatusLine(ref y, r.x, "FutuRift", platform.FutuRiftStatus, platform.FutuRiftActive);
            }

            if (vr != null)
            {
                var vrDot = vr.IsVrActive ? Ok : vr.DisabledByArgs ? Muted : Gold;
                StatusLine(ref y, r.x, "VR", vr.Status, vrDot, vr.IsVrActive, w - 56f);
            }

            var input = game.Controls;
            var connected = input != null && input.WheelConnected;
            string wheel;
            if (!connected) wheel = "не найден, " + (input != null ? input.ActiveDevice : "клавиатура");
            else if (forceFeedback != null && forceFeedback.Active) wheel = "G29, отдача вкл.";
            else wheel = "G29" + (forceFeedback != null && forceFeedback.Status.Length > 0 ? ", " + forceFeedback.Status : "");
            StatusLine(ref y, r.x, "Руль", wheel, connected);
            if (input != null) DrawInputBars(new Rect(r.x + 20f, y + 4f, w - 40f, 14f), input);
            y += 22f;

            if (vest != null)
            {
                var dotColor = !vest.VestEnabled ? Danger
                    : vest.PlayerConnected && vest.VestPaired ? Ok
                    : vest.PlayerConnected ? Gold
                    : Danger;
                var vestStatus = vest.VestEnabled ? $"{vest.Status} · {vest.Intensity * 100f:0}%" : "выключен";
                StatusLine(ref y, r.x, "Жилет", vestStatus, dotColor, vest.VestEnabled && vest.PlayerConnected, w - 56f);

                DrawVestGrid(r.x + 20f, y + 4f, "Грудь", vest.FrontMotors);
                DrawVestGrid(r.x + 86f, y + 4f, "Спина", vest.BackMotors);

                var summary = vest.PeakMotorLevel > 0 && vest.ActiveCuesSummary.Length > 0
                    ? $"Активно: {vest.ActiveCuesSummary}"
                    : "в покое";
                Text(new Rect(r.x + 152f, y + 24f, w - 172f, 48f), summary, _tiny,
                    vest.PeakMotorLevel > 0 ? Cyan : Muted, TextAnchor.MiddleLeft, true);
            }

            Text(new Rect(r.x + 20f, r.y + h - 76f, w - 40f, 24f), "F2 жилет · F3/F4 инв. · F5 2DOF · F6/F7 и F11/F12 сила", _tiny, Muted, TextAnchor.MiddleLeft);
            Text(new Rect(r.x + 20f, r.y + h - 52f, w - 40f, 24f), "F8 стоп · I/K/J/L оси · V тест жилета · F9 авто · F10 сброс", _tiny, Muted, TextAnchor.MiddleLeft);
            Text(new Rect(r.x + 20f, r.y + h - 28f, w - 40f, 24f), "Backspace / □ — центр VR · Home — переподкл. VR", _tiny, Muted, TextAnchor.MiddleLeft);
        }

        private void DrawVestGrid(float x, float y, string label, int[] motors)
        {
            Text(new Rect(x, y, 56f, 18f), label, _tiny, Muted, TextAnchor.MiddleLeft);
            const float cw = 10f, ch = 7f, gap = 3f;
            var top = y + 20f;
            for (var row = 0; row < HapticVestController.Rows; row++)
            for (var col = 0; col < HapticVestController.Cols; col++)
            {
                var idx = row * HapticVestController.Cols + col;
                var level = motors != null && idx < motors.Length ? Mathf.Clamp01(motors[idx] / 100f) : 0f;
                var color = level > 0.01f
                    ? Color.Lerp(Cyan, Orange, level)
                    : new Color(1f, 1f, 1f, 0.12f);
                Fill(new Rect(x + col * (cw + gap), top + row * (ch + gap), cw, ch), color);
            }
        }

        private void DrawInputBars(Rect r, GameInput input)
        {
            var steerWidth = r.width * 0.5f;
            var steer = new Rect(r.x, r.y, steerWidth, r.height);
            Fill(steer, new Color(1f, 1f, 1f, 0.12f));
            var half = steerWidth * 0.5f;
            var s = Mathf.Clamp(input.Steer, -1f, 1f);
            Fill(s >= 0f ? new Rect(steer.x + half, steer.y, half * s, steer.height) : new Rect(steer.x + half + half * s, steer.y, -half * s, steer.height), Cyan);
            Fill(new Rect(steer.x + half - 1f, steer.y - 2f, 2f, steer.height + 4f), Color.white);

            var pedalWidth = (r.width - steerWidth - 24f) * 0.5f;
            Bar(new Rect(r.x + steerWidth + 12f, r.y, pedalWidth, r.height), input.Throttle, Ok);
            Bar(new Rect(r.x + steerWidth + 24f + pedalWidth, r.y, pedalWidth, r.height), input.Brake, Danger);
        }

        private void DrawAxisGauge(Vector2 center, float angle, string label)
        {
            const float length = 150f;
            Text(new Rect(center.x - 100f, center.y - 72f, 200f, 24f), label, _tiny, Muted, TextAnchor.MiddleCenter);
            Fill(new Rect(center.x - length * 0.5f, center.y, length, 1f), new Color(1f, 1f, 1f, 0.25f));

            var matrix = GUI.matrix;
            GUIUtility.RotateAroundPivot(angle, center * _scale);
            Fill(new Rect(center.x - length * 0.5f, center.y - 4f, length, 8f), Cyan);
            Fill(new Rect(center.x - 14f, center.y - 30f, 28f, 26f), new Color(Cyan.r, Cyan.g, Cyan.b, 0.55f));
            GUI.matrix = matrix;

            Fill(new Rect(center.x - 5f, center.y + 4f, 10f, 30f), new Color(1f, 1f, 1f, 0.35f));
        }

        private void StatusLine(ref float y, float x, string name, string value, bool ok) =>
            StatusLine(ref y, x, name, value, ok ? Ok : Danger, ok, 450f);

        private void StatusLine(ref float y, float x, string name, string value, Color dotColor, bool brightText, float textWidth)
        {
            Icon(new Rect(x + 20f, y + 8f, 11f, 11f), _dot, dotColor);
            Text(new Rect(x + 40f, y, textWidth, 26f), $"{name}: {value}", _tiny, brightText ? Color.white : Muted, TextAnchor.MiddleLeft);
            y += 27f;
        }

        // ================================================================ примитивы

        private void EnsureStyles()
        {
            if (_huge != null) return;
            _huge = MakeStyle(84, FontStyle.Bold);
            _big = MakeStyle(44, FontStyle.Bold);
            _medium = MakeStyle(28, FontStyle.Bold);
            _small = MakeStyle(23, FontStyle.Normal);
            _tiny = MakeStyle(18, FontStyle.Normal);
        }

        private static GUIStyle MakeStyle(int size, FontStyle fontStyle) => new(GUI.skin.label)
        {
            fontSize = size,
            fontStyle = fontStyle,
            richText = false,
            wordWrap = false,
            clipping = TextClipping.Overflow
        };

        private static void Text(Rect r, string text, GUIStyle style, Color color, TextAnchor anchor, bool wrap = false)
        {
            style.alignment = anchor;
            style.wordWrap = wrap;

            var shadow = new Rect(r.x + 2f, r.y + 2f, r.width, r.height);
            style.normal.textColor = new Color(0f, 0f, 0f, color.a * 0.75f);
            GUI.Label(shadow, text, style);
            style.normal.textColor = color;
            GUI.Label(r, text, style);
        }

        private static void Fill(Rect r, Color color)
        {
            var old = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(r, Texture2D.whiteTexture);
            GUI.color = old;
        }

        private static void Icon(Rect r, Texture2D texture, Color color)
        {
            var old = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(r, texture);
            GUI.color = old;
        }

        private static void Bar(Rect r, float value, Color color)
        {
            Fill(r, new Color(1f, 1f, 1f, 0.14f));
            Fill(new Rect(r.x, r.y, r.width * Mathf.Clamp01(value), r.height), color);
        }

        internal static Texture2D BuildArrow(int size) => BuildMask(size, (u, v) =>
        {
            // Треугольник остриём вверх (у текстуры ось v направлена вверх).
            var x = u * 2f - 1f;
            return Mathf.Abs(x) < (1f - v) * 0.9f && v > 0.08f;
        });

        private static Texture2D BuildDot(int size) => BuildMask(size, (u, v) =>
            new Vector2(u - 0.5f, v - 0.5f).sqrMagnitude < 0.24f);

        internal static Texture2D BuildStar(int size) => BuildMask(size, (u, v) =>
        {
            // Пятиконечная звезда: точка внутри, если её радиус меньше «зубчатого» контура.
            var p = new Vector2(u - 0.5f, v - 0.5f) * 2f;
            var angle = Mathf.Atan2(p.x, p.y);
            var sector = Mathf.Repeat(angle, Mathf.PI * 2f / 5f) / (Mathf.PI * 2f / 5f);
            var radius = Mathf.Lerp(0.42f, 1f, Mathf.Abs(sector * 2f - 1f));
            return p.magnitude < radius * 0.95f;
        });

        private static Texture2D BuildMask(int size, System.Func<float, float, bool> inside)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            var pixels = new Color32[size * size];
            for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                // 2×2 подвыборки — мягкий край без внешних текстур.
                var coverage = 0;
                for (var sy = 0; sy < 2; sy++)
                for (var sx = 0; sx < 2; sx++)
                {
                    if (inside((x + 0.25f + sx * 0.5f) / size, (y + 0.25f + sy * 0.5f) / size)) coverage++;
                }

                pixels[y * size + x] = new Color32(255, 255, 255, (byte)(coverage * 255 / 4));
            }

            tex.SetPixels32(pixels);
            tex.Apply();
            return tex;
        }
    }
}
