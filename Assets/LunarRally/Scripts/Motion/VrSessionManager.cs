using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.XR;
using UnityEngine.XR;
using UnityEngine.XR.Management;

namespace LunarRally
{
    /// <summary>
    /// Управляет OpenXR-сессией (Meta Quest Link и другие OpenXR-шлемы) и посадкой пилота в кабине.
    /// Если шлем подключён — включает стерео-рендеринг и трекинг головы, снимает ограничение VSync монитора.
    /// Если шлема нет (или передан -novr / -autotest) — игра плавно работает на обычном мониторе.
    /// </summary>
    [DefaultExecutionOrder(-300)]
    public class VrSessionManager : MonoBehaviour
    {
        private const float StartupWaitTimeout = 2.0f;
        private const float AutoRecenterTimeout = 0.6f;

        [SerializeField] private Transform recenterOffset;
        [SerializeField] private Camera mainCamera;
        [SerializeField] private TrackedPoseDriver poseDriver;
        [SerializeField] private GameInput input;
        [SerializeField] private GameManager game;

        private static readonly Color ToastInfo = new(0.8f, 0.92f, 1f);
        private static readonly Color ToastWarn = new(1f, 0.72f, 0.3f);
        private static readonly List<XRDisplaySubsystem> DisplaySubsystems = new();
        private static readonly List<XRInputSubsystem> InputSubsystems = new();

        public bool IsVrActive { get; private set; }
        public bool DisabledByArgs { get; private set; }
        public string Status { get; private set; } = "инициализация";
        public string DeviceName { get; private set; } = "";
        public TrackedPoseDriver PoseDriver => poseDriver;

        private InputAction _posAction;
        private InputAction _rotAction;
        private InputAction _stateAction;
        private XRInputSubsystem _subscribedInput;
        private bool _awaitingDisplay;
        private float _awaitDeadline;
        private bool _pendingAutoRecenter;
        private float _autoRecenterEarliest;
        private float _autoRecenterDeadline;
        private bool _originConfigured;
        private bool _wasUserPresent;
        private bool _homeWasPressed;
        private bool _stopped;

        private void Awake()
        {
            ConfigurePoseDriver();

            var args = Environment.GetCommandLineArgs();
            if (HasArg(args, "-autotest") || HasArg(args, "-autotestMission") || HasArg(args, "-novr"))
            {
                DisabledByArgs = true;
                Status = "выключен (без VR)";
            }
        }

        private IEnumerator Start()
        {
            if (DisabledByArgs) yield break;

            // XRManagement рекомендует инициализировать loader после завершения старта графики (1 кадр).
            yield return null;
            TryStartVr();
        }

        private void OnDisable()
        {
            StopVr();
        }

        private void OnApplicationQuit()
        {
            StopVr();
        }

        private void OnDestroy()
        {
            UnsubscribeOrigin();
            StopVr();
            if (poseDriver != null)
            {
                poseDriver.enabled = false;
                poseDriver.positionInput = default;
                poseDriver.rotationInput = default;
                poseDriver.trackingStateInput = default;
            }

            _posAction?.Dispose();
            _rotAction?.Dispose();
            _stateAction?.Dispose();
            _posAction = null;
            _rotAction = null;
            _stateAction = null;
        }

        private void Update()
        {
            if (DisabledByArgs) return;

            var kb = Keyboard.current;
            var homePressed = kb != null && kb.homeKey.isPressed;
            if (homePressed && !_homeWasPressed)
            {
                if (IsVrActive)
                {
                    RecenterHead();
                    game?.ShowToast("Центровка VR выполнена", ToastInfo);
                }
                else
                {
                    var started = TryStartVr();
                    game?.ShowToast(started || _awaitingDisplay ? "Подключение VR (OpenXR)..." : $"VR: {Status}",
                        started || _awaitingDisplay ? ToastInfo : ToastWarn);
                }
            }
            _homeWasPressed = homePressed;

            var running = IsDisplayRunning();
            if (running)
            {
                _awaitingDisplay = false;
                if (!IsVrActive) SyncVrState(true);
            }
            else if (_awaitingDisplay)
            {
                if (Time.realtimeSinceStartup >= _awaitDeadline)
                {
                    _awaitingDisplay = false;
                    StopVr("монитор (шлем не найден)");
                }
            }
            else if (IsVrActive)
            {
                SyncVrState(false);
                Status = "монитор (шлем отключён)";
            }

            if (IsVrActive)
            {
                if (!_originConfigured) ConfigureTrackingOrigin();

                var head = InputDevices.GetDeviceAtXRNode(XRNode.Head);
                if (head.isValid && head.TryGetFeatureValue(UnityEngine.XR.CommonUsages.userPresence, out var present))
                {
                    if (present && !_wasUserPresent) ScheduleRecenter(0.35f);
                    _wasUserPresent = present;
                }

                if (_pendingAutoRecenter && mainCamera != null)
                {
                    var now = Time.realtimeSinceStartup;
                    if (now >= _autoRecenterEarliest)
                    {
                        var hasPose = mainCamera.transform.localPosition.sqrMagnitude > 1e-6f ||
                                      Quaternion.Angle(Quaternion.identity, mainCamera.transform.localRotation) > 0.1f;
                        if (hasPose || now >= _autoRecenterDeadline)
                        {
                            RecenterHead();
                            _pendingAutoRecenter = false;
                        }
                    }
                }

                if (input != null && input.RecenterPressed)
                {
                    RecenterHead();
                    game?.ShowToast("Центровка VR выполнена", ToastInfo);
                }
            }
        }

        public bool TryStartVr()
        {
            if (DisabledByArgs)
            {
                Status = "выключен (без VR)";
                return false;
            }

            _stopped = false;
            var general = XRGeneralSettings.Instance;
            var manager = general != null ? general.Manager : null;
            if (manager == null)
            {
                Status = "OpenXR не настроен";
                return false;
            }

            try
            {
                if (manager.activeLoader != null)
                {
                    if (IsDisplayRunning())
                    {
                        SyncVrState(true);
                        return true;
                    }

                    manager.StopSubsystems();
                    manager.DeinitializeLoader();
                }

                manager.automaticLoading = false;
                manager.automaticRunning = false;
                manager.InitializeLoaderSync();

                if (manager.activeLoader == null)
                {
                    Status = "монитор (шлем не найден)";
                    SyncVrState(false);
                    return false;
                }

                manager.StartSubsystems();
                if (IsDisplayRunning())
                {
                    _awaitingDisplay = false;
                    SyncVrState(true);
                    return true;
                }

                // В OpenXR сессия иногда переходит в XrReady в ближайшие кадры.
                _awaitingDisplay = true;
                _awaitDeadline = Time.realtimeSinceStartup + StartupWaitTimeout;
                Status = "ожидание шлема OpenXR...";
                return false;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[VrSessionManager] Ошибка запуска OpenXR: {e.Message}");
                SafeDeinitialize(manager);
                Status = "ошибка запуска XR";
                SyncVrState(false);
                return false;
            }
        }

        public void StopVr() => StopVr(DisabledByArgs ? "выключен (без VR)" : "выключен");

        private void StopVr(string reason)
        {
            if (_stopped && !IsVrActive)
            {
                if (!string.IsNullOrEmpty(reason)) Status = reason;
                return;
            }

            _stopped = true;
            _awaitingDisplay = false;
            _pendingAutoRecenter = false;
            UnsubscribeOrigin();

            var general = XRGeneralSettings.Instance;
            var manager = general != null ? general.Manager : null;
            SafeDeinitialize(manager);

            SyncVrState(false);
            Status = reason;
        }

        public void ScheduleRecenter(float delay = 0f)
        {
            _pendingAutoRecenter = true;
            _autoRecenterEarliest = Time.realtimeSinceStartup + Mathf.Max(0f, delay);
            _autoRecenterDeadline = _autoRecenterEarliest + AutoRecenterTimeout;
        }

        /// <summary>
        /// Выравнивает посадку пилота в кабине: текущая позиция головы становится нулём,
        /// а взгляд направляется строго вперёд по курсу лунохода с сохранением истинного горизонта.
        /// Работает чисто локально через VrRecenterOffset без асинхронного TryRecenter(), чтобы не было двойного вычитания.
        /// </summary>
        public void RecenterHead()
        {
            if (recenterOffset == null || mainCamera == null) return;

            var headPos = mainCamera.transform.localPosition;
            var fwd = mainCamera.transform.localRotation * Vector3.forward;
            fwd.y = 0f;
            var headYaw = fwd.sqrMagnitude > 0.001f
                ? Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg
                : mainCamera.transform.localRotation.eulerAngles.y;

            var yawCancel = Quaternion.Euler(0f, -headYaw, 0f);
            recenterOffset.localRotation = yawCancel;
            recenterOffset.localPosition = -(yawCancel * headPos);
        }

        private void ConfigurePoseDriver()
        {
            if (poseDriver == null) return;

            poseDriver.enabled = false;
            poseDriver.trackingType = TrackedPoseDriver.TrackingType.RotationAndPosition;
            poseDriver.updateType = TrackedPoseDriver.UpdateType.UpdateAndBeforeRender;

            _posAction = new InputAction("HMD Position", InputActionType.Value, "<XRHMD>/centerEyePosition");
            _rotAction = new InputAction("HMD Rotation", InputActionType.Value, "<XRHMD>/centerEyeRotation");
            _stateAction = new InputAction("HMD Tracking State", InputActionType.Value, "<XRHMD>/trackingState");

            poseDriver.positionInput = new InputActionProperty(_posAction);
            poseDriver.rotationInput = new InputActionProperty(_rotAction);
            poseDriver.trackingStateInput = new InputActionProperty(_stateAction);
        }

        private void SyncVrState(bool active)
        {
            IsVrActive = active;
            if (active)
            {
                // Без сброса vSyncCount OpenXR тормозит под частоту монитора вместо 72/90/120 Гц шлема.
                QualitySettings.vSyncCount = 0;
                if (poseDriver != null) poseDriver.enabled = true;
                _originConfigured = false;
                ConfigureTrackingOrigin();
                ScheduleRecenter(0.25f);

                var head = InputDevices.GetDeviceAtXRNode(XRNode.Head);
                _wasUserPresent = head.isValid && head.TryGetFeatureValue(UnityEngine.XR.CommonUsages.userPresence, out var present) && present;
                DeviceName = head.isValid && !string.IsNullOrEmpty(head.name)
                    ? head.name
                    : (!string.IsNullOrEmpty(XRSettings.loadedDeviceName) ? XRSettings.loadedDeviceName : "OpenXR");
                Status = $"{DeviceName} (OpenXR)";
            }
            else
            {
                QualitySettings.vSyncCount = 1;
                if (poseDriver != null) poseDriver.enabled = false;
                if (mainCamera != null) mainCamera.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                if (recenterOffset != null) recenterOffset.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                DeviceName = "";
                _originConfigured = false;
                _wasUserPresent = false;
                UnsubscribeOrigin();
            }
        }

        private static bool IsDisplayRunning()
        {
            if (!XRSettings.isDeviceActive) return false;
            SubsystemManager.GetSubsystems(DisplaySubsystems);
            for (var i = 0; i < DisplaySubsystems.Count; i++)
            {
                if (DisplaySubsystems[i] != null && DisplaySubsystems[i].running) return true;
            }

            return false;
        }

        private void ConfigureTrackingOrigin()
        {
            SubsystemManager.GetSubsystems(InputSubsystems);
            if (InputSubsystems.Count == 0) return;

            for (var i = 0; i < InputSubsystems.Count; i++)
            {
                var sub = InputSubsystems[i];
                if (sub == null || !sub.running) continue;
                if ((sub.GetSupportedTrackingOriginModes() & TrackingOriginModeFlags.Device) != 0)
                {
                    sub.TrySetTrackingOriginMode(TrackingOriginModeFlags.Device);
                }

                if (_subscribedInput != sub)
                {
                    UnsubscribeOrigin();
                    _subscribedInput = sub;
                    _subscribedInput.trackingOriginUpdated += OnTrackingOriginUpdated;
                }

                _originConfigured = true;
            }
        }

        private void OnTrackingOriginUpdated(XRInputSubsystem subsystem)
        {
            if (IsVrActive) ScheduleRecenter(0.25f);
        }

        private void UnsubscribeOrigin()
        {
            if (_subscribedInput != null)
            {
                _subscribedInput.trackingOriginUpdated -= OnTrackingOriginUpdated;
                _subscribedInput = null;
            }
        }

        private static void SafeDeinitialize(XRManagerSettings manager)
        {
            if (manager == null || manager.activeLoader == null) return;
            try
            {
                manager.StopSubsystems();
                manager.DeinitializeLoader();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[VrSessionManager] Ошибка остановки OpenXR: {e.Message}");
            }
        }

        private static bool HasArg(string[] args, string flag)
        {
            for (var i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }
    }
}
