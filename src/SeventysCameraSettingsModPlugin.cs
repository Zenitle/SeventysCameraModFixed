using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx;
using GorillaNetworking;
using TMPro;
using Unity.Cinemachine;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace SeventysCameraSettingsMod
{
    internal class PluginInfo
    {
        public const string GUID = "com.seventy.gorillatag.seventyscamerasettingsmod";
        public const string Name = "SeventysCameraSettingsMod";
        public const string Version = "1.1.1";
    }

    internal enum SpectatorMode
    {
        Shoulder,
        FirstPerson,
        Freecam,
        Rig,
        RigHead
    }

    // SeventysCameraSettingsMod, ported to the current Gorilla Tag.
    //
    // The mod works on the desktop view only, like the old mod:
    //  * It takes control of the game's own Shoulder Camera (the camera that
    //    draws the desktop window). The VR headset camera (Main Camera) is
    //    never touched, so the VR view stays in first person.
    //  * Its CinemachineBrain is paused while the mod is on. When the mod is
    //    off, the camera transform, FOV, near clip and brain are put back, so
    //    the game's normal desktop view returns.
    //  * While a game menu overlay is open (the game switches both cameras to
    //    the UI layers), the mod pauses and lets the game drive the camera.
    //
    // Keys (same as the old mod):
    //   Mouse wheel = FOV
    //   F1          = free cam toggle
    //   Enter       = first person toggle
    //   Tab         = show/hide UI
    //   W A S D     = move (in free cam), Space/Ctrl = up/down, Shift = boost
    //   Arrow keys  = rotate, Z = reset rotation
    //   1-9         = spectate player (third person)
    //   Shift+1-9   = spectate player (first person)
    //   Ctrl+1-9    = arena look-at target, Ctrl+0 = back to yourself
    //   0           = first person view
    //   P           = place waypoint (in free cam)
    //   O           = waypoint mode toggle
    //   I           = delete waypoints
    [DefaultExecutionOrder(10000)]
    [BepInPlugin(PluginInfo.GUID, PluginInfo.Name, PluginInfo.Version)]
    public class SeventysCameraSettingsPlugin : BaseUnityPlugin
    {
        private const float ReadyRetrySeconds = 0.25f;
        private const float LookSmoothingFactor = 0.1f;
        private const float SliderMoveSpeedXFactor = 5f;
        private const float SliderRotSpeedXFactor = 150f;
        private const float MainSpeed = 10f;
        private const float ShiftAdd = 20f;
        private const float MaxShift = 100f;
        private const float LatchAnimationTime = 3f;
        private const float RotationResetTime = 0.3f;
        private const float ArenaSwitchCooldown = 5f;
        private const float StatusSeconds = 3f;
        private const float MaxPitch = 89f;
        private const float MinFov = 5f;
        private const float MaxFov = 165f;
        private const float MinNearClip = 0.01f;
        private const float MaxNearClip = 3f;
        private const float FovLerp = 0.08f;
        private const float TabDebounceSeconds = 0.2f;
        private const string AuthorUrl = "https://7seventy0.carrd.co/";
        private const int WindowId = 0x5E17;
        private const float PanelWidth = 392f;
        private const float PanelHeight = 448f;

        // The shoulder offset and latching offsets used by the old mod.
        private static readonly Vector3 DefaultShoulderOffset = new Vector3(0.2412f, 0.4459f, -1.6936f);
        private static readonly Vector3 ThirdPersonOffset = new Vector3(-0.263f, 0.4f, -2.4989f);
        private static readonly Vector3 FirstPersonHeadOffset = new Vector3(0f, 0.12f, 0f);

        // The default slider values from the old UI bundle.
        private float nearClipSliderValue = 0.13f;
        private float moveSpeedSliderValue = 0.13f;
        private float rotationSpeedSliderValue = 0.664f;
        private float smoothingSliderValue = 0.739f;

        // Game camera state.
        private bool ready;
        private float nextReadyAttempt;
        private Camera gameCamera;
        private Transform gameCamTransform;
        private Transform mainTransform;
        private Camera mainCamera;
        private CinemachineBrain gameBrain;

        // Camera state owned by the mod. The game can copy the LCK camera onto
        // the Shoulder Camera every Update, so the mod never reads the pose or
        // FOV back from the camera; it keeps its own values and writes them in
        // LateUpdate, after the game's Update.
        private Vector3 modPos;
        private Quaternion modRot = Quaternion.identity;
        private float shownFov = 60f;

        // Saved game camera state, put back when the mod turns off.
        private Transform origParent;
        private Vector3 origLocalPos;
        private Quaternion origLocalRot;
        private Vector3 origLocalScale;
        private float origFov;
        private float origNearClip;
        private bool origBrainEnabled;

        // Mode state.
        private SpectatorMode mode = SpectatorMode.Shoulder;
        private bool freecam;
        private bool isFPSview;
        private bool isInWayPointMode;
        private bool latchAnimating;
        private bool resetAnimating;
        private float resetStartTime;
        private Vector2 resetStartAngles;
        private bool allowedToFreecam = true;
        private bool lookAtState;
        private bool modelState = true;
        private bool arenaModeState;
        private bool overlayActive;
        private Vector3 overlaySavedPos;
        private Quaternion overlaySavedRot;

        private Vector3 shoulderLocalPos = DefaultShoulderOffset;
        private Quaternion shoulderLocalRot = Quaternion.identity;
        private Vector2 lookAngles = Vector2.zero;
        private float fov = 60f;
        private float totalRun = 1f;
        private bool arrowsHeldThisFrame;

        private Transform rigRoot;
        private Transform rigHead;
        private Vector3 latchStartWorldPos;
        private float latchStartTime;

        private Transform arenaTarget;
        private float arenaCameraSwitchNextSwitch;

        private readonly List<Transform> points = new List<Transform>();
        private GameObject waypointRoot;
        private Material waypointMaterial;
        private int currentWaypointIndex;

        // UI state.
        private bool uiIsShown = true;
        private int selectedTab;
        private string roomCode = "ABC";
        private string trackName = "Player";
        private string statusMessage = "";
        private float statusUntil;
        private bool typingInField;
        private bool clearFocusRequested;
        private bool panelPlaced;
        private int lastTabToggleFrame = -1;
        private float lastTabToggleTime = -10f;
        private bool tabWasHeld;
        private bool legacyInputChecked;
        private bool legacyInputWorks;

        // AFK kick switch, saved and put back when the mod turns off.
        private bool afkKickSaved;
        private bool afkKickOriginal;
        private float nextAfkCheck;

        private float nextErrorLog;

        // Model.
        private GameObject model;
        private bool modelReady;
        private RenderTexture modelScreenTexture;

        // Original GUI and camera model (old scsm asset bundle).
        private AssetBundle scsmBundle;
        private GameObject uiCanvas;
        private GraphicRaycaster uiRaycaster;
        private Slider nearClipSlider;
        private Slider moveSpeedSlider;
        private Slider rotSpeedSlider;
        private Slider smoothingSlider;
        private ScsmToggleButton lookAtToggle;
        private ScsmToggleButton modelToggle;
        private ScsmToggleButton arenaToggle;
        private Text infoFovText;
        private Text infoPosText;
        private Text infoRotText;
        private Text infoFpsText;
        private Text infoFreecamText;
        private Button plugButton;
        private ScrollRect scrollRect;
        private ScsmTabGroup tabGroup;
        private bool uiReady;
        private bool fallbackImgui;
        private int lastPlugClickFrame = -1;
        private AssetBundleCreateRequest pendingBundleRequest;
        private float nextInfoUpdate;
        private GameObject hoveredUi;
        private GameObject pressedUi;
        private GameObject dragUi;
        private bool customUiInputActive;
        private readonly List<RaycastResult> raycastResults = new List<RaycastResult>();
        private readonly List<Material> createdMaterials = new List<Material>();

        // GUI.
        private bool stylesBuilt;
        private Rect panelRect = new Rect(24f, 24f, PanelWidth, PanelHeight);
        private Texture2D panelTex;
        private Texture2D headerTex;
        private Texture2D accentTex;
        private Texture2D buttonTex;
        private Texture2D buttonHoverTex;
        private Texture2D buttonOnTex;
        private Texture2D tabTex;
        private Texture2D tabOnTex;
        private Texture2D fieldTex;
        private GUIStyle windowStyle;
        private GUIStyle titleStyle;
        private GUIStyle hintStyle;
        private GUIStyle statusStyle;
        private GUIStyle labelStyle;
        private GUIStyle valueStyle;
        private GUIStyle infoStyle;
        private GUIStyle helpStyle;
        private GUIStyle compStyle;
        private GUIStyle teamStyle;
        private GUIStyle buttonStyle;
        private GUIStyle buttonOnStyle;
        private GUIStyle tabStyle;
        private GUIStyle tabOnStyle;
        private GUIStyle textFieldStyle;

        // The old mod used sliderValue / 10 as the slerp amount.
        private float Smoothing
        {
            get { return smoothingSliderValue * LookSmoothingFactor; }
        }

        private string ModeName
        {
            get
            {
                if (isInWayPointMode)
                {
                    return "WAYPOINT";
                }
                switch (mode)
                {
                    case SpectatorMode.FirstPerson:
                        return "FIRST PERSON";
                    case SpectatorMode.Freecam:
                        return "FREE CAM";
                    case SpectatorMode.Rig:
                        return "SPECTATE";
                    case SpectatorMode.RigHead:
                        return "SPECTATE (HEAD)";
                    default:
                        return "SHOULDER";
                }
            }
        }

        private void Awake()
        {
            Logger.LogInfo(PluginInfo.Name + " " + PluginInfo.Version + " loaded. Tab = UI, F1 = free cam, Enter = first person.");
        }

        private void Update()
        {
            try
            {
                if (!ready)
                {
                    if (Time.unscaledTime >= nextReadyAttempt)
                    {
                        nextReadyAttempt = Time.unscaledTime + ReadyRetrySeconds;
                        TryTakeOver();
                    }
                    return;
                }

                if (gameCamera == null || gameCamTransform == null)
                {
                    ReleaseCamera();
                    return;
                }

                EnsureMainCamera();
                if (mainCamera == null || mainTransform == null)
                {
                    return;
                }

                HandleAfkKick();
                HandleInput();
                HandleUiPointer();
            }
            catch (Exception e)
            {
                LogThrottled("Update", e);
            }
        }

        private void LateUpdate()
        {
            if (!ready)
            {
                return;
            }

            try
            {
                if (gameCamera == null || gameCamTransform == null)
                {
                    ReleaseCamera();
                    return;
                }

                EnsureMainCamera();
                if (mainCamera == null || mainTransform == null)
                {
                    return;
                }

                // Keep Cinemachine from moving the camera while the mod owns it.
                if (gameBrain != null && gameBrain.enabled)
                {
                    gameBrain.enabled = false;
                }

                UpdateAllowedToFreecam();
                if (!allowedToFreecam && (mode == SpectatorMode.Freecam || isInWayPointMode))
                {
                    ReturnToShoulder();
                }

                // The game sets both cameras to the UI layers while a menu
                // overlay (age check, reports, and so on) is open. Pause for
                // that time and let the game move the camera for the menu.
                bool overlay = gameCamera.cullingMask == mainCamera.cullingMask;
                if (overlay != overlayActive)
                {
                    overlayActive = overlay;
                    if (overlay)
                    {
                        overlaySavedPos = modPos;
                        overlaySavedRot = modRot;
                        Logger.LogInfo("Game menu is open. The mod camera pauses so the normal UI shows.");
                    }
                    else
                    {
                        if (mode == SpectatorMode.Freecam)
                        {
                            modPos = overlaySavedPos;
                            modRot = overlaySavedRot;
                        }
                        Logger.LogInfo("Game menu closed. The mod camera is back.");
                    }
                }
                if (overlay)
                {
                    SyncOriginalUi();
                    UpdateModelVisibility();
                    return;
                }

                if (arenaTarget == null || !arenaTarget.gameObject.activeInHierarchy)
                {
                    arenaTarget = mainTransform;
                }

                bool anglesActive = arrowsHeldThisFrame;
                if (resetAnimating)
                {
                    float t = Mathf.Clamp01((Time.time - resetStartTime) / RotationResetTime);
                    if (t >= 1f)
                    {
                        lookAngles = Vector2.zero;
                        resetAnimating = false;
                    }
                    else
                    {
                        lookAngles = Vector2.Lerp(resetStartAngles, Vector2.zero, t);
                    }
                    anglesActive = true;
                }

                if (isInWayPointMode)
                {
                    if (points.Count == 0)
                    {
                        StopWaypointMode();
                    }
                    else
                    {
                        UpdateWaypointFollow();
                        ApplyCameraSettings();
                        SyncOriginalUi();
                        UpdateModelVisibility();
                        return;
                    }
                }

                Vector3 newPos = modPos;
                Quaternion newRot = modRot;

                if (mode == SpectatorMode.Shoulder)
                {
                    newPos = mainTransform.position + mainTransform.rotation * shoulderLocalPos;
                    newRot = mainTransform.rotation * shoulderLocalRot *
                             Quaternion.Euler(lookAngles.x, lookAngles.y, 0f);
                }
                else if (mode == SpectatorMode.FirstPerson)
                {
                    newPos = mainTransform.position;
                    newRot = Quaternion.Lerp(modRot, mainTransform.rotation, Mathf.Clamp01(Smoothing * 1.6f));
                }
                else if (mode == SpectatorMode.Freecam)
                {
                    if (anglesActive)
                    {
                        newRot = Quaternion.Euler(lookAngles.x, lookAngles.y, 0f);
                    }
                    newPos = modPos + FreecamMoveDelta(newRot);
                }
                else
                {
                    Vector3 targetPos;
                    Quaternion targetRot;
                    if (!TryGetRigPose(out targetPos, out targetRot))
                    {
                        ReturnToShoulder();
                    }
                    else
                    {
                        newPos = targetPos;
                        if (latchAnimating)
                        {
                            float t = Mathf.Clamp01((Time.time - latchStartTime) / LatchAnimationTime);
                            float eased = 1f - Mathf.Pow(1f - t, 3f);
                            newPos = Vector3.Lerp(latchStartWorldPos, targetPos, eased);
                            if (t >= 1f)
                            {
                                latchAnimating = false;
                            }
                        }
                        newRot = targetRot * Quaternion.Euler(lookAngles.x, lookAngles.y, 0f);
                    }
                }

                modPos = newPos;
                modRot = newRot;

                // Look at the tracked target. Arrow keys always win, like the old mod.
                if (lookAtState && !isFPSview && arenaTarget != null && !arrowsHeldThisFrame)
                {
                    Vector3 lookDirection = arenaTarget.position - modPos;
                    if (lookDirection.sqrMagnitude > 0.0001f)
                    {
                        modRot = Quaternion.Slerp(
                            modRot, Quaternion.LookRotation(lookDirection), Mathf.Clamp01(Smoothing));
                    }
                }

                if (arenaModeState && allowedToFreecam && mode == SpectatorMode.Freecam)
                {
                    UpdateArena();
                }

                gameCamTransform.SetPositionAndRotation(modPos, modRot);
                ApplyCameraSettings();
                SyncOriginalUi();
                UpdateModelVisibility();
            }
            catch (Exception e)
            {
                LogThrottled("LateUpdate", e);
            }
        }

        // ---- Setup ----

        private void TryTakeOver()
        {
            GorillaTagger tagger = GorillaTagger.Instance;
            if (tagger == null)
            {
                return;
            }

            Camera main = Camera.main;
            if (main == null && tagger.mainCamera != null)
            {
                main = tagger.mainCamera.GetComponent<Camera>();
            }
            if (main == null)
            {
                return;
            }

            GameObject thirdPerson = tagger.thirdPersonCamera;
            if (thirdPerson == null || !thirdPerson.activeInHierarchy)
            {
                return;
            }

            // The desktop view camera is a child of Third Person Camera.
            Camera shoulder = thirdPerson.GetComponentInChildren<Camera>(true);
            if (shoulder == null)
            {
                GameObject shoulderGo = GameObject.Find("Shoulder Camera");
                if (shoulderGo != null)
                {
                    shoulder = shoulderGo.GetComponent<Camera>();
                }
            }
            if (shoulder == null || shoulder == main)
            {
                return;
            }

            TakeOver(main, shoulder);
        }

        private void TakeOver(Camera main, Camera shoulder)
        {
            mainCamera = main;
            mainTransform = main.transform;

            gameCamera = shoulder;
            gameCamTransform = shoulder.transform;

            // Save the game camera state so it can be put back.
            origParent = gameCamTransform.parent;
            origLocalPos = gameCamTransform.localPosition;
            origLocalRot = gameCamTransform.localRotation;
            origLocalScale = gameCamTransform.localScale;
            origFov = shoulder.fieldOfView;
            origNearClip = shoulder.nearClipPlane;

            // Let this object drive the Shoulder Camera directly.
            gameBrain = shoulder.GetComponent<CinemachineBrain>();
            if (gameBrain == null)
            {
                gameBrain = shoulder.GetComponentInChildren<CinemachineBrain>(true);
            }
            if (gameBrain != null)
            {
                origBrainEnabled = gameBrain.enabled;
                gameBrain.enabled = false;
            }

            shoulderLocalPos = DefaultShoulderOffset;
            shoulderLocalRot = Quaternion.identity;

            float startFov = shoulder.fieldOfView;
            if (startFov < MinFov || startFov > MaxFov || float.IsNaN(startFov))
            {
                startFov = 60f;
            }
            fov = startFov;
            shownFov = startFov;

            mode = SpectatorMode.Shoulder;
            freecam = false;
            isFPSview = false;
            isInWayPointMode = false;
            latchAnimating = false;
            resetAnimating = false;
            lookAngles = Vector2.zero;
            totalRun = 1f;
            currentWaypointIndex = 0;
            rigRoot = null;
            rigHead = null;
            arenaTarget = mainTransform;
            overlayActive = false;

            modPos = mainTransform.position + mainTransform.rotation * shoulderLocalPos;
            modRot = mainTransform.rotation * shoulderLocalRot;
            gameCamTransform.SetPositionAndRotation(modPos, modRot);
            gameCamera.fieldOfView = shownFov;
            gameCamera.nearClipPlane = Mathf.Clamp(nearClipSliderValue * 0.5f, MinNearClip, MaxNearClip);

            uiIsShown = true;
            uiReady = false;
            modelReady = false;
            fallbackImgui = false;
            // Mark ready before the coroutine starts. Unity runs the first
            // part of a coroutine at once, and that part checks this flag.
            ready = true;
            StopAllCoroutines();
            StartCoroutine(LoadOriginalContent());
            Logger.LogInfo(PluginInfo.Name + " is ready. Desktop view camera is on. Tab = show/hide UI.");
        }

        private void EnsureMainCamera()
        {
            if (mainCamera == null)
            {
                Camera c = Camera.main;
                if (c == null)
                {
                    GorillaTagger tagger = GorillaTagger.Instance;
                    if (tagger != null && tagger.mainCamera != null)
                    {
                        c = tagger.mainCamera.GetComponent<Camera>();
                    }
                }
                if (c != null)
                {
                    mainCamera = c;
                    mainTransform = c.transform;
                }
            }
            if (mainTransform == null && mainCamera != null)
            {
                mainTransform = mainCamera.transform;
            }
        }

        private void ReleaseCamera()
        {
            try
            {
                if (afkKickSaved)
                {
                    PhotonNetworkController pnc = PhotonNetworkController.Instance;
                    if (pnc != null)
                    {
                        pnc.disableAFKKick = afkKickOriginal;
                    }
                    afkKickSaved = false;
                }

                StopAllCoroutines();
                DestroyOriginalUi();
                DestroyModel();
                DeleteCreatedMaterials();
                UnloadBundle();
                ClearWaypoints(false);

                if (gameBrain != null)
                {
                    gameBrain.enabled = origBrainEnabled;
                }
                if (gameCamTransform != null)
                {
                    if (origParent != null)
                    {
                        gameCamTransform.SetParent(origParent, false);
                    }
                    gameCamTransform.localPosition = origLocalPos;
                    gameCamTransform.localRotation = origLocalRot;
                    gameCamTransform.localScale = origLocalScale;
                }
                if (gameCamera != null)
                {
                    gameCamera.fieldOfView = origFov;
                    gameCamera.nearClipPlane = origNearClip;
                }

                gameCamera = null;
                gameCamTransform = null;
                gameBrain = null;
                origParent = null;
                mainCamera = null;
                mainTransform = null;
                rigRoot = null;
                rigHead = null;
                arenaTarget = null;
                latchAnimating = false;
                resetAnimating = false;
                isInWayPointMode = false;
                freecam = false;
                isFPSview = false;
                overlayActive = false;
                uiReady = false;
                modelReady = false;
                fallbackImgui = false;
                uiIsShown = true;
                hoveredUi = null;
                pressedUi = null;
                dragUi = null;
                customUiInputActive = false;
                ready = false;
            }
            catch (Exception e)
            {
                Logger.LogWarning(PluginInfo.Name + " (Release): " + e.Message);
            }
        }

        // ---- AFK kick ----

        private void HandleAfkKick()
        {
            if (Time.unscaledTime < nextAfkCheck)
            {
                return;
            }
            nextAfkCheck = Time.unscaledTime + 1f;

            PhotonNetworkController pnc = PhotonNetworkController.Instance;
            if (pnc == null)
            {
                return;
            }
            if (!afkKickSaved)
            {
                afkKickOriginal = pnc.disableAFKKick;
                afkKickSaved = true;
            }
            if (!pnc.disableAFKKick)
            {
                pnc.disableAFKKick = true;
            }
        }

        // ---- Input ----

        private bool TabPressedThisFrame(Keyboard kb)
        {
            bool pressed = false;
            bool held = false;
            try
            {
                if (kb.tabKey.wasPressedThisFrame)
                {
                    pressed = true;
                }
                held = kb.tabKey.isPressed;
            }
            catch (Exception)
            {
            }
            if (held && !tabWasHeld)
            {
                pressed = true;
            }
            tabWasHeld = held;

            // Fallback for the legacy input manager, if the game has it on.
            if (!legacyInputChecked)
            {
                legacyInputChecked = true;
                try
                {
                    Input.GetKeyDown(KeyCode.Tab);
                    legacyInputWorks = true;
                }
                catch (Exception)
                {
                    legacyInputWorks = false;
                }
            }
            if (legacyInputWorks)
            {
                try
                {
                    if (Input.GetKeyDown(KeyCode.Tab))
                    {
                        pressed = true;
                    }
                }
                catch (Exception)
                {
                    legacyInputWorks = false;
                }
            }
            return pressed;
        }

        private void ToggleUi(string source)
        {
            if (Time.frameCount == lastTabToggleFrame)
            {
                return;
            }
            if (Time.unscaledTime - lastTabToggleTime < TabDebounceSeconds)
            {
                return;
            }
            lastTabToggleFrame = Time.frameCount;
            lastTabToggleTime = Time.unscaledTime;

            uiIsShown = !uiIsShown;
            clearFocusRequested = true;
            typingInField = false;
            if (!uiIsShown)
            {
                ClearCustomUiPointer();
            }
            if (uiCanvas != null)
            {
                uiCanvas.SetActive(uiIsShown);
            }
            Logger.LogInfo("UI " + (uiIsShown ? "shown" : "hidden") + " (" + source + ").");
        }

        private void HandleInput()
        {
            arrowsHeldThisFrame = false;

            Keyboard kb = Keyboard.current;
            if (kb != null)
            {
                if (TabPressedThisFrame(kb))
                {
                    ToggleUi("keyboard");
                }

                bool blocked = typingInField || overlayActive;
                if (typingInField && (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame || kb.escapeKey.wasPressedThisFrame))
                {
                    clearFocusRequested = true;
                }

                if (!blocked)
                {
                    if (kb.f1Key.wasPressedThisFrame)
                    {
                        ToggleFreecam();
                    }
                    if (kb.enterKey.wasPressedThisFrame)
                    {
                        ToggleFirstPerson();
                    }

                    bool ctrl = kb.leftCtrlKey.isPressed;
                    bool shift = kb.shiftKey.isPressed;

                    if (DigitWasPressed(kb, 1)) { HandleDigitPressed(1, ctrl, shift); }
                    if (DigitWasPressed(kb, 2)) { HandleDigitPressed(2, ctrl, shift); }
                    if (DigitWasPressed(kb, 3)) { HandleDigitPressed(3, ctrl, shift); }
                    if (DigitWasPressed(kb, 4)) { HandleDigitPressed(4, ctrl, shift); }
                    if (DigitWasPressed(kb, 5)) { HandleDigitPressed(5, ctrl, shift); }
                    if (DigitWasPressed(kb, 6)) { HandleDigitPressed(6, ctrl, shift); }
                    if (DigitWasPressed(kb, 7)) { HandleDigitPressed(7, ctrl, shift); }
                    if (DigitWasPressed(kb, 8)) { HandleDigitPressed(8, ctrl, shift); }
                    if (DigitWasPressed(kb, 9)) { HandleDigitPressed(9, ctrl, shift); }

                    if (kb.digit0Key.wasPressedThisFrame)
                    {
                        if (ctrl)
                        {
                            ResetArenaTarget();
                        }
                        else
                        {
                            SetFirstPerson();
                        }
                    }

                    if (kb.pKey.wasPressedThisFrame)
                    {
                        NewPoint();
                    }
                    if (kb.oKey.wasPressedThisFrame)
                    {
                        ToggleWaypointMode();
                    }
                    if (kb.iKey.wasPressedThisFrame)
                    {
                        ClearWaypoints(true);
                    }
                    if (kb.zKey.wasPressedThisFrame)
                    {
                        ResetRotation();
                    }

                    float rotSpeed = rotationSpeedSliderValue * SliderRotSpeedXFactor;
                    float dt = Time.deltaTime;
                    if (kb.leftArrowKey.isPressed)
                    {
                        lookAngles.y -= rotSpeed * dt;
                        arrowsHeldThisFrame = true;
                    }
                    if (kb.rightArrowKey.isPressed)
                    {
                        lookAngles.y += rotSpeed * dt;
                        arrowsHeldThisFrame = true;
                    }
                    if (kb.upArrowKey.isPressed)
                    {
                        lookAngles.x -= rotSpeed * dt;
                        arrowsHeldThisFrame = true;
                    }
                    if (kb.downArrowKey.isPressed)
                    {
                        lookAngles.x += rotSpeed * dt;
                        arrowsHeldThisFrame = true;
                    }

                    if (arrowsHeldThisFrame)
                    {
                        resetAnimating = false;
                        lookAngles.x = Mathf.Clamp(NormalizeAngle(lookAngles.x), -MaxPitch, MaxPitch);
                        lookAngles.y = NormalizeAngle(lookAngles.y);
                    }
                }
            }

            Mouse mouse = Mouse.current;
            if (mouse != null && !typingInField && !overlayActive)
            {
                float scroll = mouse.scroll.ReadValue().y;
                if (scroll < 0f)
                {
                    fov += 5f;
                    fov = Mathf.Clamp(fov, MinFov, MaxFov);
                }
                else if (scroll > 0f)
                {
                    fov -= 5f;
                    fov = Mathf.Clamp(fov, MinFov, MaxFov);
                }
            }
        }

        private static bool DigitWasPressed(Keyboard kb, int number)
        {
            switch (number)
            {
                case 1: return kb.digit1Key.wasPressedThisFrame;
                case 2: return kb.digit2Key.wasPressedThisFrame;
                case 3: return kb.digit3Key.wasPressedThisFrame;
                case 4: return kb.digit4Key.wasPressedThisFrame;
                case 5: return kb.digit5Key.wasPressedThisFrame;
                case 6: return kb.digit6Key.wasPressedThisFrame;
                case 7: return kb.digit7Key.wasPressedThisFrame;
                case 8: return kb.digit8Key.wasPressedThisFrame;
                case 9: return kb.digit9Key.wasPressedThisFrame;
            }
            return false;
        }

        private void HandleDigitPressed(int number, bool ctrl, bool shift)
        {
            if (ctrl)
            {
                SetArenaTarget(number);
                return;
            }
            if (arenaModeState)
            {
                return;
            }
            LatchOnToPlayer(number - 1, shift);
        }

        // ---- Camera modes ----

        private void ToggleFreecam()
        {
            if (mode == SpectatorMode.Freecam)
            {
                ReturnToShoulder();
                return;
            }
            if (!allowedToFreecam)
            {
                Notify("Free cam is off in public rooms.");
                return;
            }
            EnterFreecam(false);
        }

        private void EnterFreecam(bool silent)
        {
            if (!allowedToFreecam)
            {
                Notify("Free cam is off in public rooms.");
                return;
            }

            StopWaypointMode();
            rigRoot = null;
            rigHead = null;
            latchAnimating = false;
            resetAnimating = false;
            mode = SpectatorMode.Freecam;
            freecam = true;
            isFPSview = false;

            Vector3 e = modRot.eulerAngles;
            lookAngles = new Vector2(Mathf.Clamp(NormalizeAngle(e.x), -MaxPitch, MaxPitch), NormalizeAngle(e.y));
            modRot = Quaternion.Euler(lookAngles.x, lookAngles.y, 0f);
            gameCamTransform.rotation = modRot;
            totalRun = 1f;

            if (!silent)
            {
                Logger.LogInfo("Free cam ON. WASD = move, Space/Ctrl = up/down, arrows = look, F1 = back.");
            }
        }

        private void ReturnToShoulder()
        {
            StopWaypointMode();
            rigRoot = null;
            rigHead = null;
            latchAnimating = false;
            resetAnimating = false;
            mode = SpectatorMode.Shoulder;
            freecam = false;
            isFPSview = false;
            lookAngles = Vector2.zero;
            Logger.LogInfo("Camera back on the shoulder view.");
        }

        private void ToggleFirstPerson()
        {
            if (mode == SpectatorMode.FirstPerson)
            {
                ReturnToShoulder();
                return;
            }
            SetFirstPerson();
        }

        private void SetFirstPerson()
        {
            StopWaypointMode();
            rigRoot = null;
            rigHead = null;
            latchAnimating = false;
            resetAnimating = false;
            mode = SpectatorMode.FirstPerson;
            freecam = false;
            isFPSview = true;
            lookAngles = Vector2.zero;
            Logger.LogInfo("First person view ON. Enter = back to shoulder view.");
        }

        private void LatchOnToPlayer(int index, bool firstPerson)
        {
            if (arenaModeState)
            {
                return;
            }

            List<VRRig> rigs = GetOtherRigs();
            if (rigs.Count == 0)
            {
                Notify("No other players to spectate.");
                return;
            }
            if (index < 0)
            {
                index = 0;
            }
            if (index >= rigs.Count)
            {
                index = rigs.Count - 1;
            }

            VRRig rig = rigs[index];
            if (rig == null || rig.head == null || rig.head.rigTarget == null)
            {
                Notify("That player is not ready.");
                return;
            }
            Transform head = rig.head.rigTarget;
            if (!head.gameObject.activeInHierarchy)
            {
                Notify("That player is not active.");
                return;
            }

            StopWaypointMode();
            rigRoot = rig.transform;
            rigHead = head;
            mode = firstPerson ? SpectatorMode.RigHead : SpectatorMode.Rig;
            freecam = false;
            isFPSview = false;
            lookAngles = Vector2.zero;
            resetAnimating = false;

            Vector3 targetPos;
            Quaternion targetRot;
            if (!TryGetRigPose(out targetPos, out targetRot))
            {
                ReturnToShoulder();
                return;
            }

            latchStartWorldPos = modPos;
            latchStartTime = Time.time;
            latchAnimating = true;

            Logger.LogInfo("Now spectating " + RigName(rig) + (firstPerson ? " In first person!" : ""));
        }

        private bool TryGetRigPose(out Vector3 pos, out Quaternion rot)
        {
            pos = Vector3.zero;
            rot = Quaternion.identity;

            if (rigHead == null || !rigHead.gameObject.activeInHierarchy)
            {
                return false;
            }

            if (mode == SpectatorMode.RigHead)
            {
                rot = rigHead.rotation;
                pos = rigHead.position + rot * FirstPersonHeadOffset;
                return true;
            }

            Transform upright = rigRoot != null && rigRoot.gameObject.activeInHierarchy ? rigRoot : rigHead;
            rot = upright.rotation;
            pos = rigHead.position + rot * ThirdPersonOffset;
            return true;
        }

        private Vector3 FreecamMoveDelta(Quaternion rot)
        {
            if (typingInField)
            {
                return Vector3.zero;
            }
            Keyboard kb = Keyboard.current;
            if (kb == null)
            {
                return Vector3.zero;
            }

            float dt = Time.deltaTime;
            Vector3 p = GetBaseInput(kb);
            if (p.sqrMagnitude > 0f)
            {
                if (kb.leftShiftKey.isPressed)
                {
                    totalRun += dt;
                    p = p * totalRun * ShiftAdd;
                    p.x = Mathf.Clamp(p.x, -MaxShift, MaxShift);
                    p.y = Mathf.Clamp(p.y, -MaxShift, MaxShift);
                    p.z = Mathf.Clamp(p.z, -MaxShift, MaxShift);
                }
                else
                {
                    totalRun = Mathf.Clamp(totalRun * 0.5f, 1f, 1000f);
                    p = p * MainSpeed;
                }

                p = p * dt;
                return rot * p;
            }
            return Vector3.zero;
        }

        private Vector3 GetBaseInput(Keyboard kb)
        {
            Vector3 p = Vector3.zero;
            float speed = moveSpeedSliderValue * SliderMoveSpeedXFactor;

            if (kb.wKey.isPressed)
            {
                p += new Vector3(0f, 0f, speed);
            }
            if (kb.sKey.isPressed)
            {
                p += new Vector3(0f, 0f, -speed);
            }
            if (kb.aKey.isPressed)
            {
                p += new Vector3(-speed, 0f, 0f);
            }
            if (kb.dKey.isPressed)
            {
                p += new Vector3(speed, 0f, 0f);
            }
            if (kb.leftCtrlKey.isPressed)
            {
                p += new Vector3(0f, -0.5f * speed, 0f);
            }
            if (kb.spaceKey.isPressed)
            {
                p += new Vector3(0f, 0.5f * speed, 0f);
            }
            return p;
        }

        private void ResetRotation()
        {
            resetAnimating = true;
            resetStartTime = Time.time;
            resetStartAngles = lookAngles;
        }

        // ---- Waypoints and arena ----

        private void NewPoint()
        {
            if (mode != SpectatorMode.Freecam)
            {
                Notify("Place waypoints in free cam (F1).");
                return;
            }
            if (!allowedToFreecam)
            {
                Notify("Free cam is off in public rooms.");
                return;
            }

            GameObject point = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            point.name = "Seventys Waypoint " + (points.Count + 1);
            point.transform.position = modPos;
            point.transform.rotation = modRot;
            point.transform.localScale = new Vector3(0.25f, 0.25f, 0.25f);

            Collider col = point.GetComponent<Collider>();
            if (col != null)
            {
                Destroy(col);
            }

            Renderer renderer = point.GetComponent<Renderer>();
            if (renderer != null)
            {
                renderer.sharedMaterial = GetWaypointMaterial();
            }

            EnsureWaypointRoot();
            if (waypointRoot != null)
            {
                point.transform.SetParent(waypointRoot.transform, true);
            }

            points.Add(point.transform);
            Notify("Waypoint " + points.Count + " placed.");
        }

        private Material GetWaypointMaterial()
        {
            if (waypointMaterial == null)
            {
                Shader shader = FindGameShader("Universal Render Pipeline/Lit");
                if (shader == null)
                {
                    shader = FindGameShader("Universal Render Pipeline/Unlit");
                }
                if (shader == null)
                {
                    try
                    {
                        shader = Shader.Find("Standard");
                    }
                    catch (Exception)
                    {
                    }
                }
                if (shader == null)
                {
                    try
                    {
                        shader = Shader.Find("Unlit/Color");
                    }
                    catch (Exception)
                    {
                    }
                }
                if (shader != null)
                {
                    waypointMaterial = new Material(shader);
                    waypointMaterial.color = new Color(0.9f, 0.92f, 1f, 1f);
                    if (waypointMaterial.HasProperty("_BaseColor"))
                    {
                        waypointMaterial.SetColor("_BaseColor", new Color(0.9f, 0.92f, 1f, 1f));
                    }
                }
            }
            return waypointMaterial;
        }

        private void EnsureWaypointRoot()
        {
            if (waypointRoot == null)
            {
                waypointRoot = new GameObject("Seventys Waypoints");
                DontDestroyOnLoad(waypointRoot);
            }
        }

        private void ToggleWaypointMode()
        {
            if (points.Count == 0)
            {
                Notify("Place a waypoint first (P in free cam).");
                return;
            }
            if (!allowedToFreecam)
            {
                Notify("Free cam is off in public rooms.");
                return;
            }
            if (isInWayPointMode)
            {
                StopWaypointMode();
                Notify("Waypoint mode off.");
                return;
            }
            if (mode != SpectatorMode.Freecam)
            {
                EnterFreecam(true);
            }
            if (mode != SpectatorMode.Freecam)
            {
                return;
            }
            isInWayPointMode = true;
            currentWaypointIndex = 0;
            Notify("Waypoint mode ON (" + points.Count + " points).");
            Logger.LogInfo("Waypoint mode ON (" + points.Count + " points).");
        }

        private void StopWaypointMode()
        {
            isInWayPointMode = false;
            currentWaypointIndex = 0;
        }

        private void ClearWaypoints(bool notify)
        {
            bool hadPoints = points.Count > 0 || isInWayPointMode;
            for (int i = points.Count - 1; i >= 0; i--)
            {
                Transform p = points[i];
                if (p != null)
                {
                    p.gameObject.SetActive(false);
                    Destroy(p.gameObject);
                }
            }
            points.Clear();
            currentWaypointIndex = 0;
            isInWayPointMode = false;

            if (waypointRoot != null)
            {
                waypointRoot.SetActive(false);
                Destroy(waypointRoot);
                waypointRoot = null;
            }
            if (waypointMaterial != null)
            {
                Destroy(waypointMaterial);
                waypointMaterial = null;
            }

            if (notify && hadPoints)
            {
                Notify("Waypoints cleared.");
            }
        }

        private void UpdateWaypointFollow()
        {
            if (points.Count == 0)
            {
                StopWaypointMode();
                return;
            }

            if (currentWaypointIndex < 0 || currentWaypointIndex >= points.Count)
            {
                currentWaypointIndex = 0;
            }

            Transform pointTransform = points[currentWaypointIndex];
            if (pointTransform == null)
            {
                points.RemoveAt(currentWaypointIndex);
                currentWaypointIndex = 0;
                return;
            }

            Vector3 p = modPos;
            Quaternion r = modRot;
            if (Vector3.Distance(p, pointTransform.position) < 1f)
            {
                currentWaypointIndex = (currentWaypointIndex + 1) % points.Count;
                pointTransform = points[currentWaypointIndex];
                if (pointTransform == null)
                {
                    return;
                }
            }

            p = Vector3.MoveTowards(p, pointTransform.position, 0.2f);
            r = Quaternion.Slerp(r, pointTransform.rotation, Time.deltaTime);
            modPos = p;
            modRot = r;
            gameCamTransform.SetPositionAndRotation(p, r);
        }

        private void UpdateArena()
        {
            if (points.Count == 0)
            {
                return;
            }
            if (arenaTarget == null)
            {
                arenaTarget = mainTransform;
            }
            if (arenaTarget == null)
            {
                return;
            }

            Vector3 targetPos = arenaTarget.position;
            float closest = Mathf.Infinity;
            Transform closestPoint = null;
            for (int i = 0; i < points.Count; i++)
            {
                Transform p = points[i];
                if (p == null)
                {
                    continue;
                }
                float d = (p.position - targetPos).sqrMagnitude;
                if (d < closest)
                {
                    closest = d;
                    closestPoint = p;
                }
            }

            if (closestPoint == null)
            {
                return;
            }
            if (modPos != closestPoint.position && Time.time > arenaCameraSwitchNextSwitch)
            {
                modPos = closestPoint.position;
                arenaCameraSwitchNextSwitch = Time.time + ArenaSwitchCooldown;
            }
        }

        private void SetArenaTarget(int number)
        {
            List<VRRig> rigs = GetOtherRigs();
            if (rigs.Count == 0)
            {
                Notify("No other players to track.");
                return;
            }
            int index = Mathf.Clamp(number - 1, 0, rigs.Count - 1);
            VRRig rig = rigs[index];
            if (rig == null || rig.head == null || rig.head.rigTarget == null)
            {
                Notify("That player is not ready.");
                return;
            }
            arenaTarget = rig.head.rigTarget;
            Notify("Arena look-at target: " + RigName(rig));
            Logger.LogInfo("Arena look-at target: " + RigName(rig) + ".");
        }

        private void ResetArenaTarget()
        {
            arenaTarget = mainTransform;
            Notify("Arena look-at target: yourself.");
            Logger.LogInfo("Arena look-at target: yourself.");
        }

        // ---- Camera helpers ----

        private void UpdateAllowedToFreecam()
        {
            try
            {
                NetworkSystem ns = NetworkSystem.Instance;
                bool allowed = true;
                if (ns != null && ns.InRoom)
                {
                    allowed = ns.SessionIsPrivate;
                }
                allowedToFreecam = allowed;
            }
            catch (Exception)
            {
                allowedToFreecam = true;
            }
        }

        private void ApplyCameraSettings()
        {
            float nearclip = nearClipSliderValue * 0.5f;
            gameCamera.nearClipPlane = Mathf.Clamp(nearclip, MinNearClip, MaxNearClip);
            shownFov = Mathf.Lerp(shownFov, fov, FovLerp);
            gameCamera.fieldOfView = shownFov;
        }

        private List<VRRig> GetOtherRigs()
        {
            List<VRRig> list = new List<VRRig>();
            try
            {
                if (!VRRigCache.isInitialized)
                {
                    return list;
                }
                IReadOnlyList<VRRig> rigs = VRRigCache.ActiveRigs;
                if (rigs == null)
                {
                    return list;
                }
                VRRig local = VRRig.LocalRig;
                for (int i = 0; i < rigs.Count; i++)
                {
                    VRRig r = rigs[i];
                    if (!IsOtherRig(r, local))
                    {
                        continue;
                    }
                    list.Add(r);
                }
            }
            catch (Exception e)
            {
                LogThrottled("Rig list", e);
            }
            return list;
        }

        private int CountOtherRigs()
        {
            return GetOtherRigs().Count;
        }

        private static bool IsOtherRig(VRRig r, VRRig local)
        {
            return r != null && r != local && !r.isOfflineVRRig && !r.isLocal;
        }

        private static string RigName(VRRig rig)
        {
            if (rig == null)
            {
                return "?";
            }
            try
            {
                if (rig.Creator != null)
                {
                    string n = rig.Creator.NickName;
                    if (!string.IsNullOrEmpty(n))
                    {
                        return n;
                    }
                }
            }
            catch (Exception)
            {
            }
            return rig.name;
        }

        private static float NormalizeAngle(float angle)
        {
            angle = angle % 360f;
            if (angle > 180f)
            {
                angle -= 360f;
            }
            if (angle < -180f)
            {
                angle += 360f;
            }
            return angle;
        }

        // ---- Original GUI and camera model (old scsm asset bundle) ----

        private IEnumerator LoadOriginalContent()
        {
            byte[] bundleBytes = null;
            try
            {
                Assembly assembly = Assembly.GetExecutingAssembly();
                Stream stream = assembly.GetManifestResourceStream("SeventysCameraSettingsMod.Assets.scsm");
                if (stream == null)
                {
                    string[] names = assembly.GetManifestResourceNames();
                    for (int i = 0; i < names.Length; i++)
                    {
                        if (names[i].EndsWith("scsm", StringComparison.OrdinalIgnoreCase))
                        {
                            stream = assembly.GetManifestResourceStream(names[i]);
                            break;
                        }
                    }
                }
                if (stream != null)
                {
                    using (stream)
                    {
                        using (MemoryStream memory = new MemoryStream())
                        {
                            byte[] buffer = new byte[65536];
                            int read;
                            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                memory.Write(buffer, 0, read);
                            }
                            bundleBytes = memory.ToArray();
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Logger.LogWarning(PluginInfo.Name + " (bundle read): " + e.Message);
            }

            if (!ready)
            {
                yield break;
            }
            if (bundleBytes == null)
            {
                OnOriginalBundleFailed("The old GUI file is missing from the DLL.");
                yield break;
            }

            Logger.LogInfo(PluginInfo.Name + ": loading the old GUI and camera model from the old bundle...");
            AssetBundleCreateRequest request = AssetBundle.LoadFromMemoryAsync(bundleBytes);
            pendingBundleRequest = request;
            yield return request;
            if (pendingBundleRequest == request)
            {
                pendingBundleRequest = null;
            }
            if (!ready)
            {
                if (request.assetBundle != null)
                {
                    request.assetBundle.Unload(true);
                }
                yield break;
            }
            scsmBundle = request.assetBundle;
            if (scsmBundle == null)
            {
                OnOriginalBundleFailed("The old GUI file did not load.");
                yield break;
            }
            Logger.LogInfo(PluginInfo.Name + ": old bundle loaded. Reading the old GUI and camera model.");

            GameObject uiPrefab = FindBundlePrefab("SeventysCameraSettingsUI");
            if (uiPrefab != null)
            {
                try
                {
                    GameObject uiInstance = Instantiate(uiPrefab) as GameObject;
                    SetupOriginalUi(uiInstance);
                }
                catch (Exception e)
                {
                    Logger.LogWarning(PluginInfo.Name + " (UI setup): " + e);
                    DestroyOriginalUi();
                }
            }
            else
            {
                Logger.LogWarning(PluginInfo.Name + ": SeventysCameraSettingsUI was not found in the old bundle.");
            }

            yield return null;
            if (!ready)
            {
                yield break;
            }

            GameObject modelPrefab = FindBundlePrefab("GorilaSpectator");
            if (modelPrefab != null)
            {
                try
                {
                    GameObject modelInstance = Instantiate(modelPrefab) as GameObject;
                    SetupOriginalModel(modelInstance);
                }
                catch (Exception e)
                {
                    Logger.LogWarning(PluginInfo.Name + " (model setup): " + e);
                }
            }
            else
            {
                Logger.LogWarning(PluginInfo.Name + ": GorilaSpectator was not found in the old bundle.");
            }

            if (uiReady && modelReady)
            {
                fallbackImgui = false;
                Logger.LogInfo(PluginInfo.Name + ": original GUI and camera model loaded from the old bundle.");
            }
            else if (uiReady)
            {
                fallbackImgui = false;
                Logger.LogWarning(PluginInfo.Name + ": the old GUI loaded, but the old camera model did not load. The model will not show.");
            }
            else
            {
                OnOriginalBundleFailed("The old GUI did not load.");
            }
        }

        private void OnOriginalBundleFailed(string reason)
        {
            fallbackImgui = true;
            uiReady = false;
            Logger.LogWarning(PluginInfo.Name + ": " + reason + " Using the simple backup panel instead.");
        }

        private GameObject FindBundlePrefab(string name)
        {
            if (scsmBundle == null)
            {
                return null;
            }
            try
            {
                GameObject prefab = scsmBundle.LoadAsset<GameObject>(name);
                if (prefab != null)
                {
                    return prefab;
                }
            }
            catch (Exception)
            {
            }
            try
            {
                GameObject[] all = scsmBundle.LoadAllAssets<GameObject>();
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] != null && string.Equals(all[i].name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return all[i];
                    }
                }
            }
            catch (Exception)
            {
            }
            return null;
        }

        private static Transform FindDeep(Transform root, string name)
        {
            if (root == null)
            {
                return null;
            }
            if (root.name == name)
            {
                return root;
            }
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindDeep(root.GetChild(i), name);
                if (found != null)
                {
                    return found;
                }
            }
            return null;
        }

        private static T FindDeepComponent<T>(Transform root, string name) where T : Component
        {
            Transform t = FindDeep(root, name);
            if (t == null)
            {
                return null;
            }
            return t.GetComponent<T>();
        }

        private void SetupOriginalUi(GameObject root)
        {
            if (root == null)
            {
                return;
            }
            uiCanvas = root;
            root.name = "SeventysCameraSettingsUI";
            root.transform.SetParent(null, true);
            root.transform.localPosition = Vector3.zero;
            root.transform.localRotation = Quaternion.identity;
            root.transform.localScale = Vector3.one;

            Canvas canvas = root.GetComponent<Canvas>();
            if (canvas == null)
            {
                canvas = root.AddComponent<Canvas>();
            }
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 100;
            canvas.enabled = true;
            if (root.GetComponent<CanvasScaler>() == null)
            {
                root.AddComponent<CanvasScaler>();
            }
            uiRaycaster = root.GetComponent<GraphicRaycaster>();
            if (uiRaycaster == null)
            {
                uiRaycaster = root.AddComponent<GraphicRaycaster>();
            }

            FixUiTexts(root);

            nearClipSlider = FindDeepComponent<Slider>(root.transform, "NearClipSlider");
            moveSpeedSlider = FindDeepComponent<Slider>(root.transform, "CAMERASPEEDSLIDER");
            rotSpeedSlider = FindDeepComponent<Slider>(root.transform, "ROTATIONSPEEDSLIDER");
            smoothingSlider = FindDeepComponent<Slider>(root.transform, "SmoothingSlidergaming");

            lookAtToggle = AddToggle(root, "LookAtToggle");
            arenaToggle = AddToggle(root, "ArenaAtToggle");
            modelToggle = AddToggle(root, "ModelToggle");
            if (lookAtToggle != null)
            {
                lookAtToggle.SetFalse();
            }
            if (arenaToggle != null)
            {
                arenaToggle.SetFalse();
            }
            if (modelToggle != null)
            {
                modelToggle.Init();
                modelToggle.SetTrue();
            }
            lookAtState = lookAtToggle != null && lookAtToggle.state;
            arenaModeState = arenaToggle != null && arenaToggle.state;
            modelState = modelToggle == null || modelToggle.state;

            infoFovText = FindDeepComponent<Text>(root.transform, "CameraFOV Text");
            infoPosText = FindDeepComponent<Text>(root.transform, "CameraPOS TEXT");
            infoRotText = FindDeepComponent<Text>(root.transform, "CameraROT TEXT");
            infoFpsText = FindDeepComponent<Text>(root.transform, "CameraisFirstPerson");
            infoFreecamText = FindDeepComponent<Text>(root.transform, "CameraisFreeCam");

            plugButton = FindDeepComponent<Button>(root.transform, "PlugButton");
            if (plugButton != null)
            {
                plugButton.onClick.AddListener(OnPlugClick);
            }

            scrollRect = FindDeepComponent<ScrollRect>(root.transform, "Scroll View");

            tabGroup = root.AddComponent<ScsmTabGroup>();
            ScsmTabButton settingsTab = AddTab(root, "CameraSettingsTABButton", "Camera Settings Tab");
            ScsmTabButton infoTab = AddTab(root, "infoTABButton", "Camera Info Tab");
            ScsmTabButton compTab = AddTab(root, "CompTABButton", "CompTab");
            AddTab(root, "HelpTABButton", null);
            AddTab(root, "RoomTABButton", null);

            // The old GUI must be complete. If the bundle gave only some of
            // its controls, do not show a half-working panel.
            List<string> missing = new List<string>();
            if (nearClipSlider == null) { missing.Add("NearClipSlider"); }
            if (moveSpeedSlider == null) { missing.Add("CAMERASPEEDSLIDER"); }
            if (rotSpeedSlider == null) { missing.Add("ROTATIONSPEEDSLIDER"); }
            if (smoothingSlider == null) { missing.Add("SmoothingSlidergaming"); }
            if (lookAtToggle == null) { missing.Add("LookAtToggle"); }
            if (arenaToggle == null) { missing.Add("ArenaAtToggle"); }
            if (modelToggle == null) { missing.Add("ModelToggle"); }
            if (infoFovText == null) { missing.Add("CameraFOV Text"); }
            if (infoPosText == null) { missing.Add("CameraPOS TEXT"); }
            if (infoRotText == null) { missing.Add("CameraROT TEXT"); }
            if (infoFpsText == null) { missing.Add("CameraisFirstPerson"); }
            if (infoFreecamText == null) { missing.Add("CameraisFreeCam"); }
            if (settingsTab == null || settingsTab.tabContent == null) { missing.Add("Camera Settings Tab"); }
            if (infoTab == null || infoTab.tabContent == null) { missing.Add("Camera Info Tab"); }
            if (compTab == null || compTab.tabContent == null) { missing.Add("CompTab"); }
            int tmpCount = 0;
            try
            {
                TMP_Text[] tmpTexts = root.GetComponentsInChildren<TMP_Text>(true);
                tmpCount = tmpTexts != null ? tmpTexts.Length : 0;
            }
            catch (Exception)
            {
            }
            if (tmpCount == 0) { missing.Add("TextMeshPro texts"); }
            if (missing.Count > 0)
            {
                Logger.LogWarning(PluginInfo.Name + ": old GUI is incomplete. Missing: " + string.Join(", ", missing.ToArray()) + ".");
                DestroyOriginalUi();
                return;
            }

            tabGroup.OnTabSelected(settingsTab);

            uiReady = true;
            root.SetActive(uiIsShown);
            UpdateInfoTexts();
            Logger.LogInfo(PluginInfo.Name + ": old GUI loaded. Sliders=" +
                (nearClipSlider != null) + "/" + (moveSpeedSlider != null) + "/" + (rotSpeedSlider != null) + "/" + (smoothingSlider != null) +
                ", toggles=" + (lookAtToggle != null) + "/" + (arenaToggle != null) + "/" + (modelToggle != null) +
                ", info=" + (infoFovText != null) + ", plug=" + (plugButton != null) +
                ", tabs=" + tabGroup.tabButtons.Count + ".");
        }

        private ScsmToggleButton AddToggle(GameObject root, string name)
        {
            Transform t = FindDeep(root.transform, name);
            if (t == null)
            {
                return null;
            }
            ScsmToggleButton toggle = t.gameObject.AddComponent<ScsmToggleButton>();
            toggle.Init();
            return toggle;
        }

        private ScsmTabButton AddTab(GameObject root, string buttonName, string tabName)
        {
            Transform t = FindDeep(root.transform, buttonName);
            if (t == null)
            {
                return null;
            }
            ScsmTabButton button = t.gameObject.AddComponent<ScsmTabButton>();
            button.tabGroup = tabGroup;
            button.image = t.GetComponent<Image>();
            if (!string.IsNullOrEmpty(tabName))
            {
                Transform content = FindDeep(root.transform, tabName);
                if (content != null)
                {
                    button.tabContent = content.gameObject;
                }
            }
            if (tabGroup != null)
            {
                tabGroup.Register(button);
            }
            return button;
        }

        private void FixUiTexts(GameObject root)
        {
            // Old legacy Text components used the built-in Arial font. Newer
            // Unity versions use another built-in font, so set the built-in
            // legacy font on these labels.
            Font builtin = GetBuiltinLegacyFont();
            if (builtin != null)
            {
                try
                {
                    Text[] legacyTexts = root.GetComponentsInChildren<Text>(true);
                    for (int i = 0; i < legacyTexts.Length; i++)
                    {
                        if (legacyTexts[i] != null && legacyTexts[i].font != builtin)
                        {
                            legacyTexts[i].font = builtin;
                        }
                    }
                }
                catch (Exception e)
                {
                    Logger.LogWarning(PluginInfo.Name + " (old text fix): " + e.Message);
                }
            }

            // The old bundle has its own TextMeshPro shaders and font assets.
            // Build new materials for the old font atlases with the game's own
            // TMP shader, so the text uses the game's supported shader.
            TMP_Text[] texts = null;
            try
            {
                texts = root.GetComponentsInChildren<TMP_Text>(true);
            }
            catch (Exception e)
            {
                Logger.LogWarning(PluginInfo.Name + " (TMP find): " + e.Message);
                return;
            }
            if (texts == null || texts.Length == 0)
            {
                return;
            }

            TMP_FontAsset gameFont = GetGameDefaultTmpFont();
            Shader gameTmpShader = GetGameTmpShader(gameFont);
            int repaired = 0;
            int switched = 0;
            for (int i = 0; i < texts.Length; i++)
            {
                TMP_Text text = texts[i];
                if (text == null)
                {
                    continue;
                }
                try
                {
                    TMP_FontAsset font = text.font;
                    if (!IsTmpFontUsable(font))
                    {
                        if (gameFont != null && text.font != gameFont)
                        {
                            text.font = gameFont;
                            switched++;
                        }
                        continue;
                    }

                    Material fontMat = null;
                    try
                    {
                        fontMat = font.material;
                    }
                    catch (Exception)
                    {
                    }
                    if (gameTmpShader != null && (fontMat == null || fontMat.shader != gameTmpShader))
                    {
                        Texture atlas = GetFontAtlas(font, fontMat);
                        Material fixedFontMat = RepairTmpMaterial(fontMat, atlas, gameTmpShader);
                        try
                        {
                            font.material = fixedFontMat;
                        }
                        catch (Exception)
                        {
                        }
                        fontMat = fixedFontMat;
                        repaired++;
                    }

                    Material shared = null;
                    try
                    {
                        shared = text.fontSharedMaterial;
                    }
                    catch (Exception)
                    {
                    }
                    if (shared == null)
                    {
                        if (fontMat != null)
                        {
                            text.fontSharedMaterial = fontMat;
                        }
                        else if (gameFont != null && text.font != gameFont)
                        {
                            text.font = gameFont;
                            switched++;
                        }
                    }
                    else if (gameTmpShader != null && shared.shader != gameTmpShader)
                    {
                        Texture sharedAtlas = null;
                        try
                        {
                            if (shared.HasProperty("_MainTex"))
                            {
                                sharedAtlas = shared.GetTexture("_MainTex");
                            }
                        }
                        catch (Exception)
                        {
                        }
                        if (sharedAtlas == null)
                        {
                            sharedAtlas = GetFontAtlas(font, fontMat);
                        }
                        Material fixedShared = RepairTmpMaterial(shared, sharedAtlas, gameTmpShader);
                        text.fontSharedMaterial = fixedShared;
                        repaired++;
                    }
                }
                catch (Exception e)
                {
                    LogThrottled("TMP fix", e);
                }
            }
            try
            {
                Canvas.ForceUpdateCanvases();
            }
            catch (Exception)
            {
            }
            Logger.LogInfo(PluginInfo.Name + ": text check done. Texts=" + texts.Length + ", rebuilt font materials=" + repaired + ", default font replaced=" + switched + ", game TMP shader=" + (gameTmpShader != null ? gameTmpShader.name : "not found") + ".");
        }

        private static Font GetBuiltinLegacyFont()
        {
            string[] names = new string[] { "LegacyRuntime.ttf", "Arial.ttf" };
            for (int i = 0; i < names.Length; i++)
            {
                try
                {
                    Font font = Resources.GetBuiltinResource<Font>(names[i]);
                    if (font != null)
                    {
                        return font;
                    }
                }
                catch (Exception)
                {
                }
            }
            try
            {
                return Font.CreateDynamicFontFromOSFont("Arial", 16);
            }
            catch (Exception)
            {
            }
            return null;
        }

        private static bool IsShaderBad(Shader shader)
        {
            if (shader == null)
            {
                return true;
            }
            try
            {
                return !shader.isSupported;
            }
            catch (Exception)
            {
                return true;
            }
        }

        private TMP_FontAsset GetGameDefaultTmpFont()
        {
            try
            {
                TMP_FontAsset def = TMP_Settings.defaultFontAsset;
                if (IsTmpFontUsable(def))
                {
                    return def;
                }
            }
            catch (Exception)
            {
            }
            try
            {
                TMP_FontAsset res = Resources.Load<TMP_FontAsset>("Fonts & Materials/LiberationSans SDF");
                if (IsTmpFontUsable(res))
                {
                    return res;
                }
            }
            catch (Exception)
            {
            }
            return null;
        }

        private static Shader GetGameTmpShader(TMP_FontAsset gameFont)
        {
            if (gameFont != null)
            {
                try
                {
                    Material m = gameFont.material;
                    if (m != null && !IsShaderBad(m.shader))
                    {
                        return m.shader;
                    }
                }
                catch (Exception)
                {
                }
            }
            try
            {
                TMP_FontAsset def = TMP_Settings.defaultFontAsset;
                if (def != null && def.material != null && !IsShaderBad(def.material.shader))
                {
                    return def.material.shader;
                }
            }
            catch (Exception)
            {
            }
            return null;
        }

        private static bool IsTmpFontUsable(TMP_FontAsset font)
        {
            if (font == null)
            {
                return false;
            }
            try
            {
                if (font.characterLookupTable == null || font.characterLookupTable.Count == 0)
                {
                    return false;
                }
                Texture2D[] atlases = font.atlasTextures;
                if (atlases == null || atlases.Length == 0 || atlases[0] == null)
                {
                    return false;
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static Texture GetFontAtlas(TMP_FontAsset font, Material fontMat)
        {
            Texture atlas = null;
            if (fontMat != null)
            {
                try
                {
                    if (fontMat.HasProperty("_MainTex"))
                    {
                        atlas = fontMat.GetTexture("_MainTex");
                    }
                }
                catch (Exception)
                {
                }
                if (atlas == null)
                {
                    try
                    {
                        atlas = fontMat.mainTexture;
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            if (atlas == null && font != null)
            {
                try
                {
                    Texture2D[] atlases = font.atlasTextures;
                    if (atlases != null && atlases.Length > 0)
                    {
                        atlas = atlases[0];
                    }
                }
                catch (Exception)
                {
                }
            }
            return atlas;
        }

        private Material RepairTmpMaterial(Material oldMat, Texture atlas, Shader shader)
        {
            Material fixedMat = new Material(shader);
            fixedMat.name = (oldMat != null ? oldMat.name : "TMP Material") + " (fixed)";
            try
            {
                Texture tex = atlas;
                if (tex == null && oldMat != null)
                {
                    try
                    {
                        if (oldMat.HasProperty("_MainTex"))
                        {
                            tex = oldMat.GetTexture("_MainTex");
                        }
                    }
                    catch (Exception)
                    {
                    }
                    if (tex == null)
                    {
                        try
                        {
                            tex = oldMat.mainTexture;
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
                if (tex != null)
                {
                    fixedMat.mainTexture = tex;
                    if (fixedMat.HasProperty("_MainTex"))
                    {
                        fixedMat.SetTexture("_MainTex", tex);
                    }
                }
                if (oldMat != null)
                {
                    try
                    {
                        fixedMat.CopyPropertiesFromMaterial(oldMat);
                    }
                    catch (Exception)
                    {
                    }
                }
                if (tex != null && fixedMat.HasProperty("_MainTex"))
                {
                    fixedMat.SetTexture("_MainTex", tex);
                }
            }
            catch (Exception)
            {
            }
            createdMaterials.Add(fixedMat);
            return fixedMat;
        }

        private void SetupOriginalModel(GameObject modelInstance)
        {
            modelReady = false;
            if (modelInstance == null)
            {
                Logger.LogWarning(PluginInfo.Name + ": the old camera model prefab is empty.");
                return;
            }
            if (gameCamTransform == null)
            {
                Logger.LogWarning(PluginInfo.Name + ": cannot attach the old camera model: the camera is missing.");
                Destroy(modelInstance);
                return;
            }
            if (model != null && model != modelInstance)
            {
                DestroyModel();
            }
            model = modelInstance;
            model.name = "GorilaSpectator";
            model.transform.SetParent(gameCamTransform, false);
            model.transform.localPosition = Vector3.zero;
            model.transform.localRotation = Quaternion.identity;
            model.transform.localScale = new Vector3(0.2f, 0.2f, 0.2f);

            EnsureModelLods(model);

            Transform fakeCamTransform = FindDeep(model.transform, "FakeCam");
            if (fakeCamTransform != null)
            {
                AudioListener listener = fakeCamTransform.GetComponent<AudioListener>();
                if (listener != null)
                {
                    listener.enabled = false;
                }
                Camera fakeCam = fakeCamTransform.GetComponent<Camera>();
                if (fakeCam != null)
                {
                    // Always use a new render texture for the small screen on the
                    // model. Render textures saved in the old bundle may not work
                    // in this Unity version.
                    RenderTexture target = null;
                    try
                    {
                        RenderTexture rt = new RenderTexture(1280, 720, 16);
                        rt.name = "spectatorview_runtime";
                        rt.Create();
                        fakeCam.targetTexture = rt;
                        modelScreenTexture = rt;
                        target = rt;
                        Logger.LogInfo(PluginInfo.Name + ": made a render texture 1280x720 for the model screen (FakeCam).");
                    }
                    catch (Exception e)
                    {
                        Logger.LogWarning(PluginInfo.Name + ": could not make a render texture for FakeCam: " + e.Message);
                        target = fakeCam.targetTexture as RenderTexture;
                    }
                    if (target == null || target.width <= 0 || target.height <= 0)
                    {
                        // Without a valid render texture this extra camera would draw
                        // on the desktop screen, so turn it off.
                        fakeCam.enabled = false;
                        Logger.LogWarning(PluginInfo.Name + ": FakeCam has no valid render texture. The model screen camera is off.");
                    }
                    else
                    {
                        Logger.LogInfo(PluginInfo.Name + ": model screen camera (FakeCam) is on, render texture " + target.width + "x" + target.height + ".");
                    }
                }
            }

            FixModelMaterials(model);
            model.SetActive(modelState);
            modelReady = true;
        }

        private void EnsureModelLods(GameObject root)
        {
            // The old prefab uses LOD groups for the model parts. If a LOD group
            // did not load with its renderers, turn it off and show all parts.
            LODGroup[] groups = root.GetComponentsInChildren<LODGroup>(true);
            for (int i = 0; i < groups.Length; i++)
            {
                LODGroup group = groups[i];
                if (group == null)
                {
                    continue;
                }
                bool hasLod = false;
                try
                {
                    LOD[] lods = group.GetLODs();
                    if (lods != null)
                    {
                        for (int l = 0; l < lods.Length && !hasLod; l++)
                        {
                            Renderer[] rs = lods[l].renderers;
                            if (rs != null)
                            {
                                for (int r = 0; r < rs.Length; r++)
                                {
                                    if (rs[r] != null)
                                    {
                                        hasLod = true;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception)
                {
                }
                if (!hasLod)
                {
                    Logger.LogWarning(PluginInfo.Name + ": the model LOD group on '" + group.gameObject.name + "' is empty. Showing all parts of the model.");
                    group.enabled = false;
                    Renderer[] all = group.GetComponentsInChildren<Renderer>(true);
                    for (int r = 0; r < all.Length; r++)
                    {
                        if (all[r] != null)
                        {
                            all[r].enabled = true;
                        }
                    }
                }
            }
        }

        private void FixModelMaterials(GameObject root)
        {
            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
            Shader urpLit = FindGameShader("Universal Render Pipeline/Lit");
            Shader urpUnlit = FindGameShader("Universal Render Pipeline/Unlit");
            int replaced = 0;
            for (int r = 0; r < renderers.Length; r++)
            {
                Renderer renderer = renderers[r];
                if (renderer == null)
                {
                    continue;
                }
                Material[] materials = null;
                try
                {
                    materials = renderer.sharedMaterials;
                }
                catch (Exception)
                {
                }
                if (materials == null)
                {
                    continue;
                }
                bool changed = false;
                for (int m = 0; m < materials.Length; m++)
                {
                    Material original = materials[m];
                    if (original == null)
                    {
                        continue;
                    }
                    Material fixedMat = FixModelMaterial(original, urpLit, urpUnlit);
                    if (fixedMat != original)
                    {
                        materials[m] = fixedMat;
                        changed = true;
                        replaced++;
                    }
                }
                if (changed)
                {
                    renderer.sharedMaterials = materials;
                }
            }
            Logger.LogInfo(PluginInfo.Name + ": camera model ready. Renderers=" + renderers.Length + ", materials fixed for this game=" + replaced + ", lit shader=" + (urpLit != null ? urpLit.name : "not found") + ", unlit shader=" + (urpUnlit != null ? urpUnlit.name : "not found") + ".");
        }

        private Material FixModelMaterial(Material original, Shader urpLit, Shader urpUnlit)
        {
            if (original == null)
            {
                return null;
            }
            Shader originalShader = null;
            try
            {
                originalShader = original.shader;
            }
            catch (Exception)
            {
            }
            if (originalShader != null && originalShader.isSupported && originalShader.name.StartsWith("Universal Render Pipeline/", StringComparison.Ordinal))
            {
                return original;
            }

            // Read the saved texture directly from the old material. This also
            // works when the old Standard shader is not supported in this game.
            Texture texture = null;
            try
            {
                texture = original.GetTexture("_MainTex");
            }
            catch (Exception)
            {
            }
            if (texture == null)
            {
                try
                {
                    if (original.HasProperty("_MainTex"))
                    {
                        texture = original.GetTexture("_MainTex");
                    }
                }
                catch (Exception)
                {
                }
            }
            if (texture == null)
            {
                try
                {
                    texture = original.mainTexture;
                }
                catch (Exception)
                {
                }
            }
            bool isScreenMaterial = original.name.IndexOf("spectatorview", StringComparison.OrdinalIgnoreCase) >= 0;
            if (isScreenMaterial && modelScreenTexture != null)
            {
                texture = modelScreenTexture;
            }
            bool wantsUnlit = isScreenMaterial || texture is RenderTexture;
            Shader useShader = wantsUnlit && urpUnlit != null ? urpUnlit : (urpLit != null ? urpLit : urpUnlit);
            if (useShader == null)
            {
                return original;
            }

            Color color = Color.white;
            try
            {
                // The old materials use the default white color.
                Color oldColor = original.GetColor("_Color");
                if (oldColor.a > 0.001f)
                {
                    color = oldColor;
                }
            }
            catch (Exception)
            {
            }

            Material fixedMat = new Material(useShader);
            fixedMat.name = original.name + " (fixed)";
            if (fixedMat.HasProperty("_BaseMap"))
            {
                fixedMat.SetTexture("_BaseMap", texture);
            }
            if (fixedMat.HasProperty("_MainTex"))
            {
                fixedMat.SetTexture("_MainTex", texture);
            }
            if (fixedMat.HasProperty("_BaseColor"))
            {
                fixedMat.SetColor("_BaseColor", color);
            }
            if (fixedMat.HasProperty("_Color"))
            {
                fixedMat.SetColor("_Color", color);
            }
            if (useShader == urpLit)
            {
                float metallic = 0f;
                float smoothness = 0.5f;
                float mode = 0f;
                float cutoff = 0.5f;
                try
                {
                    metallic = ReadOldFloat(original, "_Metallic", 0f);
                    smoothness = ReadOldFloat(original, "_Glossiness", -1f);
                    if (smoothness < 0f)
                    {
                        smoothness = ReadOldFloat(original, "_Smoothness", 0.5f);
                    }
                    mode = ReadOldFloat(original, "_Mode", 0f);
                    cutoff = ReadOldFloat(original, "_Cutoff", 0.5f);
                }
                catch (Exception)
                {
                }
                if (fixedMat.HasProperty("_Metallic"))
                {
                    fixedMat.SetFloat("_Metallic", metallic);
                }
                if (fixedMat.HasProperty("_Smoothness"))
                {
                    fixedMat.SetFloat("_Smoothness", smoothness);
                }
                if (mode >= 0.5f && mode <= 1.5f)
                {
                    // Cutout material (the seal badge on the model).
                    if (fixedMat.HasProperty("_AlphaClip"))
                    {
                        fixedMat.SetFloat("_AlphaClip", 1f);
                    }
                    if (fixedMat.HasProperty("_Cutoff"))
                    {
                        fixedMat.SetFloat("_Cutoff", cutoff);
                    }
                    try
                    {
                        fixedMat.EnableKeyword("_ALPHATEST_ON");
                        fixedMat.renderQueue = 2450;
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            createdMaterials.Add(fixedMat);
            Logger.LogInfo(PluginInfo.Name + ": model material '" + original.name + "' used " + (originalShader != null ? originalShader.name : "no shader") + "; now uses " + useShader.name + " with texture " + (texture != null ? texture.name : "none") + ".");
            return fixedMat;
        }

        private static float ReadOldFloat(Material material, string property, float defaultValue)
        {
            try
            {
                if (material.HasProperty(property))
                {
                    return material.GetFloat(property);
                }
            }
            catch (Exception)
            {
            }
            try
            {
                // Saved values can still be read when the old shader is not
                // supported. A missing value reads as zero.
                float value = material.GetFloat(property);
                if (value != 0f)
                {
                    return value;
                }
            }
            catch (Exception)
            {
            }
            return defaultValue;
        }

        private static Shader FindGameShader(string name)
        {
            // First ask Unity for the shader by name. If it is not found that
            // way, look at the shaders and materials the game already uses.
            try
            {
                Shader s = Shader.Find(name);
                if (s != null && s.isSupported)
                {
                    return s;
                }
            }
            catch (Exception)
            {
            }
            try
            {
                Shader[] all = Resources.FindObjectsOfTypeAll<Shader>();
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] != null && all[i].name == name && all[i].isSupported)
                    {
                        return all[i];
                    }
                }
            }
            catch (Exception)
            {
            }
            try
            {
                Material[] mats = Resources.FindObjectsOfTypeAll<Material>();
                for (int i = 0; i < mats.Length; i++)
                {
                    if (mats[i] == null)
                    {
                        continue;
                    }
                    Shader s = mats[i].shader;
                    if (s != null && s.name == name && s.isSupported)
                    {
                        return s;
                    }
                }
            }
            catch (Exception)
            {
            }
            return null;
        }

        private void DestroyOriginalUi()
        {
            if (plugButton != null)
            {
                try
                {
                    plugButton.onClick.RemoveListener(OnPlugClick);
                }
                catch (Exception)
                {
                }
            }
            if (uiCanvas != null)
            {
                uiCanvas.SetActive(false);
                Destroy(uiCanvas);
            }
            uiCanvas = null;
            uiRaycaster = null;
            nearClipSlider = null;
            moveSpeedSlider = null;
            rotSpeedSlider = null;
            smoothingSlider = null;
            lookAtToggle = null;
            modelToggle = null;
            arenaToggle = null;
            infoFovText = null;
            infoPosText = null;
            infoRotText = null;
            infoFpsText = null;
            infoFreecamText = null;
            plugButton = null;
            scrollRect = null;
            tabGroup = null;
            uiReady = false;
            hoveredUi = null;
            pressedUi = null;
            dragUi = null;
            customUiInputActive = false;
        }

        private void DestroyModel()
        {
            modelReady = false;
            if (model != null)
            {
                model.SetActive(false);
                Destroy(model);
                model = null;
            }
            if (modelScreenTexture != null)
            {
                Destroy(modelScreenTexture);
                modelScreenTexture = null;
            }
        }

        private void DeleteCreatedMaterials()
        {
            for (int i = 0; i < createdMaterials.Count; i++)
            {
                if (createdMaterials[i] != null)
                {
                    Destroy(createdMaterials[i]);
                }
            }
            createdMaterials.Clear();
        }

        private void UnloadBundle()
        {
            if (pendingBundleRequest != null)
            {
                AssetBundleCreateRequest pending = pendingBundleRequest;
                pendingBundleRequest = null;
                try
                {
                    if (pending.isDone)
                    {
                        if (pending.assetBundle != null && pending.assetBundle != scsmBundle)
                        {
                            pending.assetBundle.Unload(true);
                        }
                    }
                    else
                    {
                        // The load coroutine was stopped. Unload the bundle when
                        // the request finishes on its own.
                        pending.completed += UnloadFinishedBundleRequest;
                    }
                }
                catch (Exception)
                {
                }
            }
            if (scsmBundle != null)
            {
                try
                {
                    scsmBundle.Unload(true);
                }
                catch (Exception e)
                {
                    Logger.LogWarning(PluginInfo.Name + " (bundle unload): " + e.Message);
                }
                scsmBundle = null;
            }
        }

        private static void UnloadFinishedBundleRequest(AsyncOperation operation)
        {
            try
            {
                AssetBundleCreateRequest request = operation as AssetBundleCreateRequest;
                if (request != null && request.assetBundle != null)
                {
                    request.assetBundle.Unload(true);
                }
            }
            catch (Exception)
            {
            }
        }

        private void UpdateModelVisibility()
        {
            if (model == null)
            {
                return;
            }
            if (model.activeSelf != modelState)
            {
                model.SetActive(modelState);
            }
        }

        // ---- Old GUI pointer input and sync ----

        private void HandleUiPointer()
        {
            if (!uiReady || uiCanvas == null || uiRaycaster == null || !uiCanvas.activeInHierarchy)
            {
                if (customUiInputActive)
                {
                    ClearCustomUiPointer();
                }
                return;
            }
            Mouse mouse = Mouse.current;
            if (mouse == null)
            {
                return;
            }

            // The old GUI does not depend on the game's EventSystem. Clicks are
            // sent straight to the controls. If the game's own EventSystem also
            // sends mouse clicks, the toggle and plug handlers ignore the
            // second click in the same frame.
            customUiInputActive = true;

            try
            {
                Vector2 screenPos = mouse.position.ReadValue();
                PointerEventData ped = new PointerEventData(null);
                ped.position = screenPos;
                raycastResults.Clear();
                uiRaycaster.Raycast(ped, raycastResults);
                GameObject hit = null;
                for (int i = 0; i < raycastResults.Count; i++)
                {
                    GameObject g = raycastResults[i].gameObject;
                    if (g != null && g.activeInHierarchy)
                    {
                        hit = g;
                        break;
                    }
                }

                bool leftDown = mouse.leftButton.isPressed;
                bool leftDownFrame = mouse.leftButton.wasPressedThisFrame;
                bool leftUpFrame = mouse.leftButton.wasReleasedThisFrame;

                if (hit != hoveredUi)
                {
                    if (hoveredUi != null)
                    {
                        ExecuteEvents.ExecuteHierarchy(hoveredUi, ped, ExecuteEvents.pointerExitHandler);
                    }
                    hoveredUi = hit;
                    if (hoveredUi != null)
                    {
                        ExecuteEvents.ExecuteHierarchy(hoveredUi, ped, ExecuteEvents.pointerEnterHandler);
                    }
                }

                if (leftDownFrame)
                {
                    ped.button = PointerEventData.InputButton.Left;
                    ped.clickCount = 1;
                    pressedUi = hit != null ? ExecuteEvents.GetEventHandler<IPointerClickHandler>(hit) : null;
                    dragUi = hit != null ? ExecuteEvents.GetEventHandler<IDragHandler>(hit) : null;
                    GameObject downTarget = hit != null ? ExecuteEvents.GetEventHandler<IPointerDownHandler>(hit) : null;
                    ped.pointerPress = downTarget;
                    ped.pointerDrag = dragUi;
                    ped.dragging = dragUi != null;
                    if (downTarget != null)
                    {
                        ExecuteEvents.Execute(downTarget, ped, ExecuteEvents.pointerDownHandler);
                    }
                    if (dragUi != null)
                    {
                        ExecuteEvents.Execute(dragUi, ped, ExecuteEvents.initializePotentialDrag);
                        ExecuteEvents.Execute(dragUi, ped, ExecuteEvents.beginDragHandler);
                    }
                }

                if (leftDown && dragUi != null && !leftDownFrame)
                {
                    ped.button = PointerEventData.InputButton.Left;
                    ped.dragging = true;
                    ExecuteEvents.Execute(dragUi, ped, ExecuteEvents.dragHandler);
                }

                if (leftUpFrame)
                {
                    ped.button = PointerEventData.InputButton.Left;
                    if (dragUi != null)
                    {
                        ped.dragging = false;
                        ExecuteEvents.Execute(dragUi, ped, ExecuteEvents.endDragHandler);
                    }
                    if (pressedUi != null && hit != null && pressedUi == ExecuteEvents.GetEventHandler<IPointerClickHandler>(hit))
                    {
                        ExecuteEvents.Execute(pressedUi, ped, ExecuteEvents.pointerClickHandler);
                    }
                    if (pressedUi != null)
                    {
                        ExecuteEvents.Execute(pressedUi, ped, ExecuteEvents.pointerUpHandler);
                    }
                    pressedUi = null;
                    dragUi = null;
                }

                float scroll = mouse.scroll.ReadValue().y;
                if (scrollRect != null && scroll != 0f && hit != null && IsUnderTransform(hit.transform, scrollRect.transform))
                {
                    PointerEventData wheel = new PointerEventData(null);
                    wheel.position = screenPos;
                    wheel.scrollDelta = new Vector2(0f, scroll);
                    ExecuteEvents.Execute(scrollRect.gameObject, wheel, ExecuteEvents.scrollHandler);
                }
            }
            catch (Exception e)
            {
                LogThrottled("UI pointer", e);
            }
        }

        private void ClearCustomUiPointer()
        {
            if (hoveredUi != null)
            {
                try
                {
                    PointerEventData ped = new PointerEventData(null);
                    ExecuteEvents.ExecuteHierarchy(hoveredUi, ped, ExecuteEvents.pointerExitHandler);
                }
                catch (Exception)
                {
                }
            }
            hoveredUi = null;
            pressedUi = null;
            dragUi = null;
            customUiInputActive = false;
        }

        private static bool IsUnderTransform(Transform t, Transform parent)
        {
            while (t != null)
            {
                if (t == parent)
                {
                    return true;
                }
                t = t.parent;
            }
            return false;
        }

        private void SyncOriginalUi()
        {
            if (!uiReady)
            {
                return;
            }
            try
            {
                if (nearClipSlider != null)
                {
                    nearClipSliderValue = Mathf.Clamp01(nearClipSlider.value);
                }
                if (moveSpeedSlider != null)
                {
                    moveSpeedSliderValue = Mathf.Clamp01(moveSpeedSlider.value);
                }
                if (rotSpeedSlider != null)
                {
                    rotationSpeedSliderValue = Mathf.Clamp01(rotSpeedSlider.value);
                }
                if (smoothingSlider != null)
                {
                    smoothingSliderValue = Mathf.Clamp01(smoothingSlider.value);
                }

                if (lookAtToggle != null)
                {
                    lookAtState = lookAtToggle.state;
                }
                if (modelToggle != null)
                {
                    modelState = modelToggle.state;
                }
                if (arenaToggle != null && arenaToggle.state != arenaModeState)
                {
                    ApplyArenaToggleState(arenaToggle.state);
                }

                if (uiCanvas != null && uiCanvas.activeSelf != uiIsShown)
                {
                    uiCanvas.SetActive(uiIsShown);
                }
                if (Time.unscaledTime >= nextInfoUpdate)
                {
                    nextInfoUpdate = Time.unscaledTime + 0.1f;
                    UpdateInfoTexts();
                }
            }
            catch (Exception e)
            {
                LogThrottled("UI sync", e);
            }
        }

        private void ApplyArenaToggleState(bool on)
        {
            arenaModeState = on;
            if (!on)
            {
                Logger.LogInfo("Arena mode OFF.");
                return;
            }
            if (!allowedToFreecam)
            {
                arenaModeState = false;
                if (arenaToggle != null)
                {
                    arenaToggle.SetFalse();
                }
                Notify("Arena mode is off in public rooms.");
                return;
            }
            arenaCameraSwitchNextSwitch = 0f;
            Logger.LogInfo("Arena mode ON.");
            if (points.Count > 0 && mode != SpectatorMode.Freecam)
            {
                EnterFreecam(true);
            }
        }

        private void UpdateInfoTexts()
        {
            try
            {
                if (infoFovText != null)
                {
                    infoFovText.text = "FOV : " + shownFov.ToString();
                }
                if (infoPosText != null)
                {
                    infoPosText.text = "POS : " + modPos.ToString();
                }
                if (infoRotText != null)
                {
                    infoRotText.text = "ROT : " + modRot.eulerAngles.ToString();
                }
                if (infoFpsText != null)
                {
                    infoFpsText.text = "isInFirstPerson ? = " + isFPSview;
                }
                if (infoFreecamText != null)
                {
                    infoFreecamText.text = "isInFreeCam? = " + freecam;
                }
            }
            catch (Exception)
            {
            }
        }

        private void OnPlugClick()
        {
            if (Time.frameCount == lastPlugClickFrame)
            {
                return;
            }
            lastPlugClickFrame = Time.frameCount;
            try
            {
                Application.OpenURL(AuthorUrl);
            }
            catch (Exception)
            {
            }
        }

        // ---- Actions from the UI ----

        private void JoinRoom()
        {
            string code = roomCode == null ? "" : roomCode.Trim();
            if (code.Length == 0)
            {
                Notify("Type a room code first.");
                return;
            }

            PhotonNetworkController pnc = PhotonNetworkController.Instance;
            if (pnc == null)
            {
                Notify("The network is not ready yet.");
                return;
            }

            try
            {
                pnc.AttemptToJoinSpecificRoom(code, JoinType.Solo);
                Notify("Joining room " + code + "...");
                Logger.LogInfo("Joining room " + code + ".");
            }
            catch (Exception e)
            {
                Notify("Could not join: " + e.Message);
                LogThrottled("Join room", e);
            }
        }

        private void TrackObject()
        {
            string targetName = trackName == null ? "" : trackName.Trim();
            if (targetName.Length == 0)
            {
                Notify("Type a GameObject name first.");
                return;
            }

            GameObject go = GameObject.Find(targetName);
            if (go == null)
            {
                Notify("GameObject not found: " + targetName);
                return;
            }

            arenaTarget = go.transform;
            Notify("Tracking " + targetName + ".");
            Logger.LogInfo("Tracking GameObject " + targetName + ".");
        }

        private void ToggleArenaMode()
        {
            if (arenaModeState)
            {
                arenaModeState = false;
                Notify("Arena mode OFF.");
                Logger.LogInfo("Arena mode OFF.");
                return;
            }
            if (!allowedToFreecam)
            {
                Notify("Arena mode is off in public rooms.");
                return;
            }

            arenaModeState = true;
            arenaCameraSwitchNextSwitch = 0f;
            Logger.LogInfo("Arena mode ON.");
            if (points.Count == 0)
            {
                Notify("Arena mode ON. Place waypoints with P in free cam.");
            }
            else if (mode != SpectatorMode.Freecam)
            {
                EnterFreecam(true);
                Notify("Arena mode ON. Camera jumps between waypoints.");
            }
            else
            {
                Notify("Arena mode ON.");
            }
        }

        private void Notify(string message)
        {
            statusMessage = message;
            statusUntil = Time.unscaledTime + StatusSeconds;
        }

        private void LogThrottled(string where, Exception e)
        {
            if (Time.unscaledTime < nextErrorLog)
            {
                return;
            }
            nextErrorLog = Time.unscaledTime + 5f;
            Logger.LogWarning(PluginInfo.Name + " (" + where + "): " + e);
        }

        // ---- GUI ----

        private void OnGUI()
        {
            if (!ready)
            {
                return;
            }

            // Tab also comes in as a GUI key event. This covers text fields
            // and game builds where the key state is used by the UI first.
            Event ev = Event.current;
            if (ev != null && ev.type == EventType.KeyDown && ev.keyCode == KeyCode.Tab)
            {
                bool physicallyHeld = false;
                Keyboard kbNow = Keyboard.current;
                if (kbNow != null)
                {
                    try
                    {
                        physicallyHeld = kbNow.tabKey.isPressed;
                    }
                    catch (Exception)
                    {
                    }
                }
                ev.Use();
                // Held keys send more key down events (key repeat); ignore them.
                if (!(physicallyHeld && tabWasHeld))
                {
                    ToggleUi("gui");
                }
                if (!uiIsShown)
                {
                    return;
                }
            }

            if (!stylesBuilt && fallbackImgui)
            {
                BuildStyles();
            }
            if (clearFocusRequested)
            {
                GUIUtility.keyboardControl = 0;
                clearFocusRequested = false;
                typingInField = false;
            }
            if (!uiIsShown)
            {
                typingInField = false;
                return;
            }

            // Same two top-left boxes as the old mod.
            DrawOriginalTopLeftBoxes();

            // The simple backup panel is only drawn if the old GUI bundle
            // could not be loaded.
            if (fallbackImgui)
            {
                float scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 1.75f);
                Matrix4x4 old = GUI.matrix;
                GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(scale, scale, 1f));

                float viewWidth = Screen.width / scale;
                float viewHeight = Screen.height / scale;
                if (!panelPlaced)
                {
                    panelPlaced = true;
                    panelRect.x = Mathf.Max(250f, viewWidth - PanelWidth - 24f);
                    panelRect.y = 24f;
                }

                panelRect = GUI.Window(WindowId, panelRect, DrawPanel, GUIContent.none, windowStyle);
                panelRect.x = Mathf.Clamp(panelRect.x, 0f, Mathf.Max(0f, viewWidth - panelRect.width));
                panelRect.y = Mathf.Clamp(panelRect.y, 0f, Mathf.Max(0f, viewHeight - panelRect.height));

                GUI.matrix = old;
            }

            string focused = GUI.GetNameOfFocusedControl();
            typingInField = focused == "RoomCodeField" || focused == "TrackNameField";
        }

        private void DrawOriginalTopLeftBoxes()
        {
            // The old mod's own IMGUI boxes: same place, same size and the
            // same default words ("ABC" and "Player").
            GUI.SetNextControlName("RoomCodeField");
            roomCode = GUI.TextArea(new Rect(10f, 10f, 200f, 20f), roomCode, 200);
            if (GUI.Button(new Rect(10f, 35f, 100f, 30f), "Join"))
            {
                clearFocusRequested = true;
                JoinRoom();
            }

            GUI.SetNextControlName("TrackNameField");
            trackName = GUI.TextArea(new Rect(10f, 100f, 200f, 20f), trackName, 200);
            if (GUI.Button(new Rect(10f, 125f, 100f, 30f), "Track"))
            {
                clearFocusRequested = true;
                TrackObject();
            }
        }

        private void DrawPanel(int id)
        {
            GUI.color = Color.white;

            GUI.DrawTexture(new Rect(0f, 0f, panelRect.width, 32f), headerTex);
            GUI.DrawTexture(new Rect(0f, 32f, panelRect.width, 2f), accentTex);
            GUI.Label(new Rect(12f, 8f, panelRect.width - 24f, 18f), "SEVENTYS CAMERA SETTINGS", titleStyle);

            float margin = 12f;
            float width = panelRect.width - margin * 2f;
            float tabY = 42f;
            float tabGap = 4f;
            float tabW = (width - tabGap * 4f) / 5f;
            float tabH = 26f;

            if (GUI.Button(new Rect(margin, tabY, tabW, tabH), "SETTINGS", selectedTab == 0 ? tabOnStyle : tabStyle))
            {
                selectedTab = 0;
                clearFocusRequested = true;
            }
            if (GUI.Button(new Rect(margin + (tabW + tabGap), tabY, tabW, tabH), "ROOM", selectedTab == 1 ? tabOnStyle : tabStyle))
            {
                selectedTab = 1;
                clearFocusRequested = true;
            }
            if (GUI.Button(new Rect(margin + (tabW + tabGap) * 2f, tabY, tabW, tabH), "INFO", selectedTab == 2 ? tabOnStyle : tabStyle))
            {
                selectedTab = 2;
                clearFocusRequested = true;
            }
            if (GUI.Button(new Rect(margin + (tabW + tabGap) * 3f, tabY, tabW, tabH), "HELP", selectedTab == 3 ? tabOnStyle : tabStyle))
            {
                selectedTab = 3;
                clearFocusRequested = true;
            }
            if (GUI.Button(new Rect(margin + (tabW + tabGap) * 4f, tabY, tabW, tabH), "COMP", selectedTab == 4 ? tabOnStyle : tabStyle))
            {
                selectedTab = 4;
                clearFocusRequested = true;
            }

            float contentTop = tabY + tabH + 10f;
            Rect content = new Rect(margin, contentTop, width, panelRect.height - contentTop - 32f);
            GUILayout.BeginArea(content);

            if (selectedTab == 0)
            {
                DrawSettingsTab();
            }
            else if (selectedTab == 1)
            {
                DrawRoomTab();
            }
            else if (selectedTab == 2)
            {
                DrawInfoTab();
            }
            else if (selectedTab == 3)
            {
                DrawHelpTab();
            }
            else
            {
                DrawCompTab();
            }

            GUILayout.EndArea();

            bool showStatus = Time.unscaledTime < statusUntil && !string.IsNullOrEmpty(statusMessage);
            GUI.Label(new Rect(margin, panelRect.height - 26f, width, 20f),
                      showStatus ? statusMessage : "Tab = show/hide panel", showStatus ? statusStyle : hintStyle);

            GUI.DragWindow(new Rect(0f, 0f, panelRect.width, 32f));
        }

        private void DrawSettingsTab()
        {
            SliderRow("NEAR CLIP PLANE SLIDER", ref nearClipSliderValue, 0f, 1f,
                      (nearClipSliderValue * 0.5f).ToString("0.000") + " m");
            SliderRow("MOVE SPEED SLIDER", ref moveSpeedSliderValue, 0f, 1f,
                      Mathf.RoundToInt(moveSpeedSliderValue * 100f) + "%");
            SliderRow("ROTATION SPEED SLIDER", ref rotationSpeedSliderValue, 0f, 1f,
                      Mathf.RoundToInt(rotationSpeedSliderValue * 100f) + "%");
            SliderRow("SMOOTHING SLIDER", ref smoothingSliderValue, 0f, 1f,
                      Mathf.RoundToInt(smoothingSliderValue * 100f) + "%");

            GUILayout.Space(6f);

            if (ToggleRow(lookAtState, "LOOK AT TOGGLE"))
            {
                lookAtState = !lookAtState;
                Logger.LogInfo("Look At toggle " + (lookAtState ? "ON" : "OFF") + ".");
                Notify("Look At " + (lookAtState ? "ON" : "OFF") + ".");
            }
            if (ToggleRow(modelState, "MODEL TOGGLE"))
            {
                modelState = !modelState;
                UpdateModelVisibility();
                Logger.LogInfo("Model toggle " + (modelState ? "ON" : "OFF") + ".");
                Notify("Model " + (modelState ? "ON" : "OFF") + ".");
            }
            if (ToggleRow(arenaModeState, "ARENA TOGGLE"))
            {
                ToggleArenaMode();
            }

            GUILayout.Space(6f);
            GUILayout.Label("View: " + ModeName, hintStyle);
        }

        private void DrawRoomTab()
        {
            GUILayout.Label("JOIN ROOM", labelStyle);
            GUILayout.Label("Type a room code in the box at the top left,", hintStyle);
            GUILayout.Label("then press Join.", hintStyle);

            GUILayout.Space(12f);

            GUILayout.Label("TRACK GAMEOBJECT", labelStyle);
            GUILayout.Label("Type a GameObject name in the box at the top left,", hintStyle);
            GUILayout.Label("then press Track.", hintStyle);

            GUILayout.Space(12f);
            string tracked = arenaTarget != null ? arenaTarget.name : "(none)";
            GUILayout.Label("Tracked: " + tracked, hintStyle);
            GUILayout.Label("Ctrl+0 = look at yourself again.", hintStyle);
        }

        private void DrawInfoTab()
        {
            if (gameCamera == null || gameCamTransform == null)
            {
                return;
            }
            GUILayout.Label("FOV : " + shownFov.ToString(), infoStyle);
            GUILayout.Label("POS : " + modPos.ToString(), infoStyle);
            GUILayout.Label("ROT : " + modRot.eulerAngles.ToString(), infoStyle);
            GUILayout.Label("isInFirstPerson ? = " + isFPSview, infoStyle);
            GUILayout.Label("isInFreeCam? = " + freecam, infoStyle);

            GUILayout.Space(8f);
            GUILayout.Label("MODE : " + ModeName, hintStyle);
            GUILayout.Label("PLAYERS : " + CountOtherRigs(), hintStyle);
            GUILayout.Label("FREE CAM ALLOWED : " + allowedToFreecam, hintStyle);
        }

        private void DrawHelpTab()
        {
            GUILayout.Label("FOV = Mouse wheel", helpStyle);
            GUILayout.Label("Free Cam = F1", helpStyle);
            GUILayout.Label("First Person = Enter", helpStyle);
            GUILayout.Label("Toggle UI = Tab", helpStyle);
            GUILayout.Label("Move = W A S D, Space up, Ctrl down", helpStyle);
            GUILayout.Label("Boost = Left Shift", helpStyle);
            GUILayout.Label("Look = Arrow keys, Z = reset rotation", helpStyle);
            GUILayout.Label("Spectate 1-9 = Number keys", helpStyle);
            GUILayout.Label("Spectate head = Shift + 1-9", helpStyle);
            GUILayout.Label("Arena target = Ctrl + 1-9", helpStyle);
            GUILayout.Label("Place waypoint = P (in free cam)", helpStyle);
            GUILayout.Label("Waypoint mode = O", helpStyle);
            GUILayout.Label("Delete waypoints = I", helpStyle);

            GUILayout.Space(8f);
            if (GUILayout.Button("PLUG", buttonStyle, GUILayout.Height(24f)))
            {
                Application.OpenURL(AuthorUrl);
            }
        }

        private void DrawCompTab()
        {
            GUILayout.Space(40f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("ABC", teamStyle);
            GUILayout.FlexibleSpace();
            GUILayout.Label("VS.", compStyle);
            GUILayout.FlexibleSpace();
            GUILayout.Label("ABC", teamStyle);
            GUILayout.EndHorizontal();
        }

        private void SliderRow(string label, ref float value, float min, float max, string valueText)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, labelStyle);
            GUILayout.FlexibleSpace();
            GUILayout.Label(valueText, valueStyle);
            GUILayout.EndHorizontal();
            value = GUILayout.HorizontalSlider(value, min, max, GUILayout.Height(16f));
            GUILayout.Space(6f);
        }

        private bool ToggleRow(bool value, string label)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, labelStyle, GUILayout.Height(24f));
            GUILayout.FlexibleSpace();
            bool clicked = GUILayout.Button(value ? "ON" : "OFF", value ? buttonOnStyle : buttonStyle,
                                            GUILayout.Width(58f), GUILayout.Height(24f));
            GUILayout.EndHorizontal();
            GUILayout.Space(4f);
            return clicked;
        }

        private Texture2D MakeTex(Color color)
        {
            Texture2D tex = new Texture2D(1, 1);
            tex.SetPixel(0, 0, color);
            tex.Apply();
            tex.hideFlags = HideFlags.HideAndDontSave;
            return tex;
        }

        private void BuildStyles()
        {
            stylesBuilt = true;

            panelTex = MakeTex(new Color(0.02f, 0.03f, 0.05f, 0.97f));
            headerTex = MakeTex(new Color(0.05f, 0.10f, 0.22f, 1f));
            accentTex = MakeTex(new Color(0.20f, 0.38f, 0.72f, 1f));
            buttonTex = MakeTex(new Color(0.06f, 0.10f, 0.18f, 1f));
            buttonHoverTex = MakeTex(new Color(0.10f, 0.17f, 0.30f, 1f));
            buttonOnTex = MakeTex(new Color(0.13f, 0.29f, 0.58f, 1f));
            tabTex = MakeTex(new Color(0.04f, 0.07f, 0.13f, 1f));
            tabOnTex = MakeTex(new Color(0.16f, 0.30f, 0.58f, 1f));
            fieldTex = MakeTex(new Color(0.08f, 0.11f, 0.18f, 1f));

            windowStyle = new GUIStyle(GUI.skin.window);
            windowStyle.normal.background = panelTex;
            windowStyle.hover.background = panelTex;
            windowStyle.active.background = panelTex;
            windowStyle.focused.background = panelTex;
            windowStyle.onNormal.background = panelTex;
            windowStyle.onHover.background = panelTex;
            windowStyle.onActive.background = panelTex;
            windowStyle.onFocused.background = panelTex;
            windowStyle.border = new RectOffset(0, 0, 0, 0);
            windowStyle.padding = new RectOffset(0, 0, 0, 0);

            titleStyle = new GUIStyle(GUI.skin.label);
            titleStyle.fontSize = 12;
            titleStyle.fontStyle = FontStyle.Bold;
            titleStyle.normal.textColor = new Color(0.93f, 0.96f, 1f, 1f);

            hintStyle = new GUIStyle(GUI.skin.label);
            hintStyle.fontSize = 10;
            hintStyle.normal.textColor = new Color(0.48f, 0.55f, 0.68f, 1f);

            statusStyle = new GUIStyle(GUI.skin.label);
            statusStyle.fontSize = 10;
            statusStyle.fontStyle = FontStyle.Bold;
            statusStyle.normal.textColor = new Color(0.65f, 0.85f, 1f, 1f);

            labelStyle = new GUIStyle(GUI.skin.label);
            labelStyle.fontSize = 10;
            labelStyle.fontStyle = FontStyle.Bold;
            labelStyle.normal.textColor = new Color(0.80f, 0.86f, 0.96f, 1f);

            valueStyle = new GUIStyle(GUI.skin.label);
            valueStyle.fontSize = 10;
            valueStyle.alignment = TextAnchor.MiddleRight;
            valueStyle.normal.textColor = new Color(0.60f, 0.72f, 0.92f, 1f);

            infoStyle = new GUIStyle(GUI.skin.label);
            infoStyle.fontSize = 12;
            infoStyle.normal.textColor = new Color(0.85f, 0.90f, 1f, 1f);

            helpStyle = new GUIStyle(GUI.skin.label);
            helpStyle.fontSize = 11;
            helpStyle.normal.textColor = new Color(0.82f, 0.86f, 0.94f, 1f);

            compStyle = new GUIStyle(GUI.skin.label);
            compStyle.fontSize = 30;
            compStyle.fontStyle = FontStyle.Bold;
            compStyle.alignment = TextAnchor.MiddleCenter;
            compStyle.normal.textColor = Color.white;

            teamStyle = new GUIStyle(GUI.skin.label);
            teamStyle.fontSize = 24;
            teamStyle.fontStyle = FontStyle.Bold;
            teamStyle.alignment = TextAnchor.MiddleCenter;
            teamStyle.normal.textColor = Color.white;

            buttonStyle = new GUIStyle(GUI.skin.button);
            buttonStyle.fontSize = 10;
            buttonStyle.fontStyle = FontStyle.Bold;
            buttonStyle.alignment = TextAnchor.MiddleCenter;
            buttonStyle.normal.background = buttonTex;
            buttonStyle.hover.background = buttonHoverTex;
            buttonStyle.active.background = buttonHoverTex;
            buttonStyle.normal.textColor = new Color(0.85f, 0.89f, 0.96f, 1f);
            buttonStyle.hover.textColor = Color.white;
            buttonStyle.active.textColor = Color.white;
            buttonStyle.border = new RectOffset(0, 0, 0, 0);
            buttonStyle.margin = new RectOffset(0, 0, 0, 0);

            buttonOnStyle = new GUIStyle(buttonStyle);
            buttonOnStyle.normal.background = buttonOnTex;
            buttonOnStyle.hover.background = buttonHoverTex;
            buttonOnStyle.active.background = buttonHoverTex;
            buttonOnStyle.normal.textColor = Color.white;

            tabStyle = new GUIStyle(buttonStyle);
            tabStyle.normal.background = tabTex;
            tabStyle.hover.background = buttonHoverTex;
            tabStyle.active.background = buttonHoverTex;

            tabOnStyle = new GUIStyle(buttonStyle);
            tabOnStyle.normal.background = tabOnTex;
            tabOnStyle.hover.background = tabOnTex;
            tabOnStyle.active.background = tabOnTex;
            tabOnStyle.normal.textColor = Color.white;

            textFieldStyle = new GUIStyle(GUI.skin.textField);
            textFieldStyle.fontSize = 12;
            textFieldStyle.normal.background = fieldTex;
            textFieldStyle.hover.background = fieldTex;
            textFieldStyle.focused.background = fieldTex;
            textFieldStyle.active.background = fieldTex;
            textFieldStyle.normal.textColor = Color.white;
            textFieldStyle.hover.textColor = Color.white;
            textFieldStyle.focused.textColor = Color.white;
            textFieldStyle.active.textColor = Color.white;
            textFieldStyle.padding = new RectOffset(6, 6, 4, 4);
            textFieldStyle.border = new RectOffset(0, 0, 0, 0);
            textFieldStyle.alignment = TextAnchor.MiddleLeft;
        }

        private void OnDisable()
        {
            ReleaseCamera();
        }

        private void OnDestroy()
        {
            ReleaseCamera();
            DestroyStyleTextures();
        }

        private void DestroyStyleTextures()
        {
            Texture2D[] textures = new Texture2D[]
            {
                panelTex, headerTex, accentTex, buttonTex, buttonHoverTex, buttonOnTex,
                tabTex, tabOnTex, fieldTex
            };
            for (int i = 0; i < textures.Length; i++)
            {
                if (textures[i] != null)
                {
                    Destroy(textures[i]);
                }
            }
            stylesBuilt = false;
        }
    }

    // Runtime behaviours for the old GUI prefab. The old mod added its own
    // TabGroup / TabButton / ToggleButton components to the bundle objects;
    // these are the same behaviours, rewritten for this plugin.
    public class ScsmToggleButton : MonoBehaviour, IPointerClickHandler, IPointerEnterHandler
    {
        public bool state = true;
        public GameObject checkIcon;
        private static int lastClickFrame = -1;

        public void Init()
        {
            if (checkIcon == null)
            {
                for (int i = 0; i < transform.childCount; i++)
                {
                    Transform child = transform.GetChild(i);
                    if (child.name == "Check")
                    {
                        checkIcon = child.gameObject;
                        break;
                    }
                }
                if (checkIcon == null && transform.childCount > 0)
                {
                    checkIcon = transform.GetChild(0).gameObject;
                }
            }
        }

        public void OnPointerClick(PointerEventData eventData)
        {
            if (lastClickFrame == Time.frameCount)
            {
                return;
            }
            lastClickFrame = Time.frameCount;
            Init();
            state = !state;
            if (checkIcon != null)
            {
                checkIcon.SetActive(state);
            }
        }

        public void OnPointerEnter(PointerEventData eventData)
        {
        }

        public void SetFalse()
        {
            Init();
            state = false;
            if (checkIcon != null)
            {
                checkIcon.SetActive(false);
            }
        }

        public void SetTrue()
        {
            Init();
            state = true;
            if (checkIcon != null)
            {
                checkIcon.SetActive(true);
            }
        }
    }

    public class ScsmTabButton : MonoBehaviour, IPointerEnterHandler, IPointerClickHandler, IPointerExitHandler
    {
        public ScsmTabGroup tabGroup;
        public Image image;
        public GameObject tabContent;

        private void Awake()
        {
            if (image == null)
            {
                image = GetComponent<Image>();
            }
        }

        public void OnPointerClick(PointerEventData eventData)
        {
            if (tabGroup != null)
            {
                tabGroup.OnTabSelected(this);
            }
        }

        public void OnPointerEnter(PointerEventData eventData)
        {
            if (tabGroup != null)
            {
                tabGroup.OnTabEnter(this);
            }
        }

        public void OnPointerExit(PointerEventData eventData)
        {
            if (tabGroup != null)
            {
                tabGroup.OnTabExit(this);
            }
        }
    }

    public class ScsmTabGroup : MonoBehaviour
    {
        public readonly List<ScsmTabButton> tabButtons = new List<ScsmTabButton>();
        public ScsmTabButton selectedTab;

        private static readonly Color IdleColor = new Color(1f, 1f, 1f, 1f);
        private static readonly Color HoverColor = new Color(0.8f, 0.8f, 0.8f, 1f);
        private static readonly Color SelectedColor = new Color(0.4f, 0.4f, 0.4f, 1f);

        public void Register(ScsmTabButton button)
        {
            if (button == null)
            {
                return;
            }
            if (!tabButtons.Contains(button))
            {
                tabButtons.Add(button);
            }
            if (button.image == null)
            {
                button.image = button.GetComponent<Image>();
            }
        }

        public void OnTabEnter(ScsmTabButton button)
        {
            if (selectedTab == null || button != selectedTab)
            {
                ResetTabs();
                if (button != null && button.image != null)
                {
                    button.image.color = HoverColor;
                }
            }
        }

        public void OnTabExit(ScsmTabButton button)
        {
            ResetTabs();
        }

        public void OnTabSelected(ScsmTabButton button)
        {
            if (button == null)
            {
                return;
            }
            selectedTab = button;
            ResetTabs();
            if (button.image != null)
            {
                button.image.color = SelectedColor;
            }
            ShowTabContentFor(button);
        }

        public void ShowTabContentFor(ScsmTabButton button)
        {
            for (int i = 0; i < tabButtons.Count; i++)
            {
                ScsmTabButton b = tabButtons[i];
                if (b == null || b.tabContent == null)
                {
                    continue;
                }
                b.tabContent.SetActive(b == button);
            }
        }

        public void ResetTabs()
        {
            for (int i = 0; i < tabButtons.Count; i++)
            {
                ScsmTabButton b = tabButtons[i];
                if (b == null || b.image == null)
                {
                    continue;
                }
                if (selectedTab != null && b == selectedTab)
                {
                    continue;
                }
                b.image.color = IdleColor;
            }
        }
    }
}
