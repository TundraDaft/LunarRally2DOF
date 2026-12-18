using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace LunarRally
{
    /// <summary>
    /// World-Space интерфейс для VR-шлема (Meta Quest): OnGUI виден только на мониторе,
    /// поэтому пилот видит целеуказание, кислород, ремонт, меню и итоги миссии в кабине.
    /// Панель оператора F1 остаётся только на мониторе (GameHud).
    /// </summary>
    public class VrHud : MonoBehaviour
    {
        [SerializeField] private GameManager game;
        [SerializeField] private MissionDirector mission;
        [SerializeField] private MotionCueing cueing;
        [SerializeField] private VrSessionManager vr;
        [SerializeField] private Camera viewCamera;

        private static readonly Color Cyan = new(0.45f, 0.95f, 1f);
        private static readonly Color Gold = new(1f, 0.8f, 0.3f);
        private static readonly Color Orange = new(1f, 0.62f, 0.2f);
        private static readonly Color Danger = new(1f, 0.32f, 0.27f);
        private static readonly Color Ok = new(0.45f, 1f, 0.55f);
        private static readonly Color Muted = new(0.75f, 0.80f, 0.86f);
        private static readonly Color PanelBg = new(0.02f, 0.03f, 0.06f, 0.72f);

        /// <summary>Для автотеста: принудительно включить World-Space Canvas даже без шлема.</summary>
        public bool ForceVisibleForTest { get; set; }

        public Canvas RootCanvas => _canvas;

        private Canvas _canvas;
        private Font _font;
        private Material _overlayMat;
        private readonly List<Object> _ownedAssets = new();

        private GameObject _drivingGroup;
        private RectTransform _arrowRect;
        private Text _objectiveText;
        private Text _distanceText;
        private RectTransform _oxygenBarFill;
        private Image _oxygenBarImage;
        private Text _oxygenText;
        private GameObject _repairBarObj;
        private RectTransform _repairBarFill;
        private Text _subNoticeText;
        private Text _countdownText;
        private GameObject _emergencyBanner;

        private GameObject _cardGroup;
        private Image _cardBg;
        private Text _cardTitle;
        private Text _cardBody;
        private Text _cardPrompt;
        private Text _cardHint;
        private GameObject _starsRow;
        private readonly Image[] _starImages = new Image[3];

        private void Awake()
        {
            BuildUi();
        }

        private void OnDestroy()
        {
            for (var i = _ownedAssets.Count - 1; i >= 0; i--)
            {
                if (_ownedAssets[i] != null) Destroy(_ownedAssets[i]);
            }
            _ownedAssets.Clear();
        }

        private void LateUpdate()
        {
            if (_canvas == null) return;

            var visible = ForceVisibleForTest || (vr != null && vr.IsVrActive);
            if (_canvas.enabled != visible) _canvas.enabled = visible;
            if (!visible || game == null) return;

            var state = game.CurrentState;
            var showDriving = state == GameManager.State.Playing || state == GameManager.State.Countdown;
            _drivingGroup.SetActive(showDriving);
            _cardGroup.SetActive(!showDriving);

            if (showDriving) UpdateDriving(state);
            else UpdateCard(state);
        }

        private void UpdateDriving(GameManager.State state)
        {
            var emergency = cueing != null && cueing.EmergencyHold;
            if (_emergencyBanner != null) _emergencyBanner.SetActive(emergency);

            if (state == GameManager.State.Countdown)
            {
                _countdownText.gameObject.SetActive(true);
                var left = Mathf.CeilToInt(game.CountdownLeft);
                _countdownText.text = left > 0 ? left.ToString() : "";
                _repairBarObj.SetActive(false);
                _subNoticeText.gameObject.SetActive(false);
            }
            else
            {
                _countdownText.gameObject.SetActive(false);
            }

            if (mission != null)
            {
                _objectiveText.text = mission.ReturningHome
                    ? "База «Заря»"
                    : $"Ретранслятор {mission.Completed + 1}/{mission.Total}";
                _distanceText.text = $"{mission.DistanceToTarget:0} м";

                // Направление к цели относительно корпуса/носа носителя камеры.
                var toTarget = mission.TargetPosition - transform.position;
                var local = transform.InverseTransformDirection(toTarget);
                var angle = Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg;
                _arrowRect.localEulerAngles = new Vector3(0f, 0f, -angle);
            }

            var oxy = game.Oxygen;
            var oxyRatio = game.MaxOxygen > 0.01f ? Mathf.Clamp01(oxy / game.MaxOxygen) : 0f;
            var oxyColor = oxy <= 25f ? Orange : Cyan;
            SetBarWidth(_oxygenBarFill, 420f, oxyRatio);
            _oxygenBarImage.color = oxyColor;
            _oxygenText.color = oxyColor;
            _oxygenText.text = $"O₂  {Mathf.CeilToInt(oxy)} с";

            if (state != GameManager.State.Playing || mission == null) return;

            if (mission.InZone && !mission.ReturningHome)
            {
                if (mission.TooFastToRepair)
                {
                    _repairBarObj.SetActive(false);
                    _subNoticeText.gameObject.SetActive(true);
                    _subNoticeText.color = Orange;
                    _subNoticeText.text = "Остановись, чтобы начать ремонт";
                }
                else
                {
                    _repairBarObj.SetActive(true);
                    SetBarWidth(_repairBarFill, 460f, mission.RepairProgress);
                    _subNoticeText.gameObject.SetActive(true);
                    _subNoticeText.color = Ok;
                    _subNoticeText.text = "РЕМОНТ";
                }

                return;
            }

            _repairBarObj.SetActive(false);
            var toasts = game.Toasts;
            if (toasts.Count > 0)
            {
                var t = toasts[toasts.Count - 1];
                var age = Time.unscaledTime - t.Time;
                var alpha = Mathf.Clamp01(3.5f - age) * Mathf.Clamp01(age * 6f);
                var c = t.Color;
                c.a *= alpha;
                _subNoticeText.gameObject.SetActive(alpha > 0.01f);
                _subNoticeText.color = c;
                _subNoticeText.text = t.Text;
            }
            else
            {
                _subNoticeText.gameObject.SetActive(false);
            }
        }

        private void UpdateCard(GameManager.State state)
        {
            switch (state)
            {
                case GameManager.State.Menu:
                    _cardBg.color = new Color(0.02f, 0.03f, 0.06f, 0.78f);
                    _cardTitle.color = Color.white;
                    _cardTitle.text = "Лунный рейс";
                    _cardBody.color = Color.white;
                    _cardBody.text = "«Заря» потеряла связь. Восстанови восемь ретрансляторов и вернись на базу, пока есть кислород.";
                    if (game.BestTime > 0f)
                    {
                        _starsRow.SetActive(true);
                        SetStars(game.BestStars);
                        _cardPrompt.color = new Color(1f, 0.82f, 0.57f);
                        _cardPrompt.text = $"Газ или Enter — в путь   ·   рекорд {GameManager.FormatTime(game.BestTime)}";
                    }
                    else
                    {
                        _starsRow.SetActive(false);
                        _cardPrompt.color = new Color(1f, 0.82f, 0.57f);
                        _cardPrompt.text = "Газ или Enter — в путь";
                    }
                    _cardHint.text = "Backspace / □ — центровка VR   ·   Esc / Options — пауза";
                    break;

                case GameManager.State.Paused:
                    _cardBg.color = new Color(0.02f, 0.03f, 0.06f, 0.84f);
                    _cardTitle.color = Color.white;
                    _cardTitle.text = "ПАУЗА";
                    _starsRow.SetActive(false);
                    _cardBody.color = Muted;
                    _cardBody.text = mission != null
                        ? $"Ретрансляторов {mission.Completed} / {mission.Total}   ·   время {GameManager.FormatTime(game.TotalTime)}"
                        : "";
                    _cardPrompt.color = Color.white;
                    _cardPrompt.text = "Options / Enter — продолжить";
                    _cardHint.text = "Backspace / □ — центровка VR   ·   M — меню   ·   Q — выход";
                    break;

                case GameManager.State.Failed:
                    _cardBg.color = new Color(0.10f, 0.01f, 0.01f, 0.84f);
                    _cardTitle.color = Danger;
                    _cardTitle.text = "КИСЛОРОД КОНЧИЛСЯ";
                    _starsRow.SetActive(false);
                    var from = mission == null || mission.Completed == 0 ? "с базы" : $"с ретранслятора {mission.Completed}";
                    _cardBody.color = Muted;
                    _cardBody.text = mission != null
                        ? $"Починено ретрансляторов: {mission.Completed} из {mission.Total}\nштраф +{game.ContinuePenalty:0} с к времени миссии"
                        : "";
                    _cardPrompt.color = Color.white;
                    _cardPrompt.text = $"Газ или Enter — продолжить {from}";
                    _cardHint.text = "M — меню   ·   Q — выход";
                    break;

                case GameManager.State.Victory:
                    _cardBg.color = new Color(0.01f, 0.05f, 0.03f, 0.84f);
                    _cardTitle.color = Ok;
                    _cardTitle.text = "МИССИЯ ВЫПОЛНЕНА";
                    _starsRow.SetActive(true);
                    SetStars(game.Stars);
                    var details = $"Время: {GameManager.FormatTime(game.TotalTime)}   ·   баллонов {game.CanistersCollected}   ·   метеориты {game.MeteorHits}";
                    if (game.PenaltyTime > 0f) details += $"\nштраф {GameManager.FormatTime(game.PenaltyTime)}";
                    details += game.NewRecord ? "\nНОВЫЙ РЕКОРД!" : $"\nлучшее время {GameManager.FormatTime(game.BestTime)}";
                    _cardBody.color = Color.white;
                    _cardBody.text = details;
                    _cardPrompt.color = Gold;
                    _cardPrompt.text = "Enter или газ — в меню";
                    _cardHint.text = $"3★ < {GameManager.FormatTime(game.ThreeStarsTime)}   ·   2★ < {GameManager.FormatTime(game.TwoStarsTime)}";
                    break;
            }
        }

        private void SetStars(int count)
        {
            for (var i = 0; i < 3; i++)
            {
                _starImages[i].color = i < count ? Gold : new Color(1f, 1f, 1f, 0.22f);
            }
        }

        private static void SetBarWidth(RectTransform rt, float maxWidth, float ratio)
        {
            var size = rt.sizeDelta;
            size.x = maxWidth * Mathf.Clamp01(ratio);
            rt.sizeDelta = size;
        }

        // ===================================================================== Построение UI

        private void BuildUi()
        {
            _font = Font.CreateDynamicFontFromOSFont(new[] { "Segoe UI", "Arial" }, 48);
            if (_font == null) _font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");

            var uiShader = Shader.Find("UI/Default");
            if (uiShader != null)
            {
                _overlayMat = new Material(uiShader) { name = "VrHudOverlay" };
                _overlayMat.SetInt("unity_GUIZTestMode", (int)CompareFunction.Always);
                _ownedAssets.Add(_overlayMat);
            }

            var whiteTex = Texture2D.whiteTexture;
            var whiteSprite = Sprite.Create(whiteTex, new Rect(0f, 0f, whiteTex.width, whiteTex.height), new Vector2(0.5f, 0.5f), 100f);
            var arrowTex = GameHud.BuildArrow(64);
            var arrowSprite = Sprite.Create(arrowTex, new Rect(0f, 0f, arrowTex.width, arrowTex.height), new Vector2(0.5f, 0.5f), 100f);
            var starTex = GameHud.BuildStar(64);
            var starSprite = Sprite.Create(starTex, new Rect(0f, 0f, starTex.width, starTex.height), new Vector2(0.5f, 0.5f), 100f);
            _ownedAssets.Add(whiteSprite);
            _ownedAssets.Add(arrowTex);
            _ownedAssets.Add(arrowSprite);
            _ownedAssets.Add(starTex);
            _ownedAssets.Add(starSprite);

            var canvasGo = new GameObject("VrHudCanvas");
            canvasGo.transform.SetParent(transform, false);
            _canvas = canvasGo.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.WorldSpace;
            _canvas.worldCamera = viewCamera;
            _canvas.sortingOrder = 100;
            _canvas.enabled = false;

            var canvasRt = canvasGo.GetComponent<RectTransform>();
            canvasRt.sizeDelta = new Vector2(1400f, 900f);
            canvasRt.localScale = Vector3.one * 0.001f;

            // --- Группа 1: лобовой HUD во время езды и отсчёта ---
            _drivingGroup = new GameObject("DrivingHud");
            var drivingRt = _drivingGroup.AddComponent<RectTransform>();
            drivingRt.SetParent(canvasRt, false);
            drivingRt.localPosition = new Vector3(0f, 240f, 1750f);
            drivingRt.sizeDelta = new Vector2(900f, 600f);

            var topBar = CreatePanel("ObjectiveBar", drivingRt, new Vector2(0f, 180f), new Vector2(720f, 126f), PanelBg, whiteSprite);
            var arrowImg = CreateImage("Arrow", topBar, new Vector2(-310f, 24f), new Vector2(46f, 46f), Orange, arrowSprite);
            _arrowRect = arrowImg.rectTransform;

            _objectiveText = CreateText("Objective", topBar, new Vector2(-60f, 24f), new Vector2(430f, 52f), 34, FontStyle.Bold, Color.white, TextAnchor.MiddleLeft);
            _distanceText = CreateText("Distance", topBar, new Vector2(245f, 24f), new Vector2(180f, 52f), 32, FontStyle.Bold, Color.white, TextAnchor.MiddleRight);

            CreateImage("OxyBg", topBar, new Vector2(-120f, -34f), new Vector2(420f, 12f), new Color(1f, 1f, 1f, 0.16f), whiteSprite);
            _oxygenBarImage = CreateImage("OxyFill", topBar, new Vector2(-330f, -34f), new Vector2(420f, 12f), Cyan, whiteSprite);
            _oxygenBarFill = _oxygenBarImage.rectTransform;
            _oxygenBarFill.pivot = new Vector2(0f, 0.5f);
            _oxygenBarFill.anchoredPosition = new Vector2(-330f, -34f);

            _oxygenText = CreateText("OxyText", topBar, new Vector2(220f, -34f), new Vector2(230f, 42f), 28, FontStyle.Bold, Cyan, TextAnchor.MiddleRight);

            _subNoticeText = CreateText("SubNotice", drivingRt, new Vector2(0f, 76f), new Vector2(820f, 50f), 32, FontStyle.Bold, Cyan, TextAnchor.MiddleCenter);

            _repairBarObj = new GameObject("RepairBar");
            var repairRt = _repairBarObj.AddComponent<RectTransform>();
            repairRt.SetParent(drivingRt, false);
            repairRt.anchoredPosition = new Vector2(0f, 34f);
            repairRt.sizeDelta = new Vector2(460f, 16f);
            CreateImage("RepairBg", repairRt, Vector2.zero, new Vector2(460f, 16f), new Color(1f, 1f, 1f, 0.18f), whiteSprite);
            var repFill = CreateImage("RepairFill", repairRt, Vector2.zero, new Vector2(0f, 16f), Ok, whiteSprite);
            _repairBarFill = repFill.rectTransform;
            _repairBarFill.pivot = new Vector2(0f, 0.5f);
            _repairBarFill.anchoredPosition = new Vector2(-230f, 0f);
            _repairBarObj.SetActive(false);

            _countdownText = CreateText("Countdown", drivingRt, new Vector2(0f, -80f), new Vector2(300f, 160f), 110, FontStyle.Bold, Color.white, TextAnchor.MiddleCenter);

            var emergencyRt = CreatePanel("EmergencyBanner", drivingRt, new Vector2(0f, -220f), new Vector2(760f, 68f), new Color(0.6f, 0.05f, 0.05f, 0.88f), whiteSprite);
            CreateText("EmergencyLabel", emergencyRt, Vector2.zero, new Vector2(740f, 60f), 28, FontStyle.Bold, Color.white, TextAnchor.MiddleCenter).text =
                "ПЛАТФОРМА ОСТАНОВЛЕНА  ·  F8 — вернуть";
            _emergencyBanner = emergencyRt.gameObject;
            _emergencyBanner.SetActive(false);

            // --- Группа 2: меню, пауза, поражение, победа ---
            _cardGroup = new GameObject("MenuCard");
            var cardRt = _cardGroup.AddComponent<RectTransform>();
            cardRt.SetParent(canvasRt, false);
            cardRt.localPosition = new Vector3(0f, 100f, 2200f);
            cardRt.sizeDelta = new Vector2(1160f, 620f);

            var cardPanel = CreatePanel("Bg", cardRt, Vector2.zero, new Vector2(1160f, 620f), PanelBg, whiteSprite);
            _cardBg = cardPanel.GetComponent<Image>();

            _cardTitle = CreateText("Title", cardPanel, new Vector2(0f, 200f), new Vector2(1060f, 110f), 68, FontStyle.Bold, Color.white, TextAnchor.MiddleCenter);
            _cardBody = CreateText("Body", cardPanel, new Vector2(0f, 55f), new Vector2(1020f, 160f), 34, FontStyle.Normal, Color.white, TextAnchor.MiddleCenter, true);

            _starsRow = new GameObject("StarsRow");
            var starsRt = _starsRow.AddComponent<RectTransform>();
            starsRt.SetParent(cardPanel, false);
            starsRt.anchoredPosition = new Vector2(0f, -65f);
            starsRt.sizeDelta = new Vector2(360f, 80f);
            for (var i = 0; i < 3; i++)
            {
                _starImages[i] = CreateImage($"Star_{i}", starsRt, new Vector2((i - 1) * 100f, 0f), new Vector2(72f, 72f), Gold, starSprite);
            }

            _cardPrompt = CreateText("Prompt", cardPanel, new Vector2(0f, -155f), new Vector2(1060f, 70f), 38, FontStyle.Bold, Gold, TextAnchor.MiddleCenter);
            _cardHint = CreateText("Hint", cardPanel, new Vector2(0f, -245f), new Vector2(1060f, 52f), 26, FontStyle.Normal, Muted, TextAnchor.MiddleCenter);
        }

        private RectTransform CreatePanel(string name, RectTransform parent, Vector2 pos, Vector2 size, Color color, Sprite sprite)
        {
            var img = CreateImage(name, parent, pos, size, color, sprite);
            return img.rectTransform;
        }

        private Image CreateImage(string name, RectTransform parent, Vector2 pos, Vector2 size, Color color, Sprite sprite)
        {
            var go = new GameObject(name);
            var rt = go.AddComponent<RectTransform>();
            rt.SetParent(parent, false);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;

            var img = go.AddComponent<Image>();
            img.sprite = sprite;
            img.color = color;
            img.raycastTarget = false;
            if (_overlayMat != null) img.material = _overlayMat;
            return img;
        }

        private Text CreateText(string name, RectTransform parent, Vector2 pos, Vector2 size, int fontSize, FontStyle style,
            Color color, TextAnchor align, bool wrap = false)
        {
            var go = new GameObject(name);
            var rt = go.AddComponent<RectTransform>();
            rt.SetParent(parent, false);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;

            var txt = go.AddComponent<Text>();
            txt.font = _font;
            txt.fontSize = fontSize;
            txt.fontStyle = style;
            txt.color = color;
            txt.alignment = align;
            txt.horizontalOverflow = wrap ? HorizontalWrapMode.Wrap : HorizontalWrapMode.Overflow;
            txt.verticalOverflow = VerticalWrapMode.Overflow;
            txt.raycastTarget = false;
            if (_overlayMat != null) txt.material = _overlayMat;
            return txt;
        }
    }
}
