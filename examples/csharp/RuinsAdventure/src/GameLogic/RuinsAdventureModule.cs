using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;
using Atlantis.Ui.Core.Text;

namespace RuinsAdventure.GameLogic;

public enum AdventureScreen : byte
{
    Title = 0,
    Playing = 1,
    Paused = 2,
    Victory = 3,
}

// Pure-managed vertical-slice sample exercising menus, HUD, physics, triggers, audio, save/load, and scene switching (Spec 0216 R1).
public sealed class RuinsAdventureModule : IGameModule
{
    private static readonly string[] CrystalHudLabels =
    {
        "CRYSTALS 0/10", "CRYSTALS 1/10", "CRYSTALS 2/10", "CRYSTALS 3/10", "CRYSTALS 4/10",
        "CRYSTALS 5/10", "CRYSTALS 6/10", "CRYSTALS 7/10", "CRYSTALS 8/10", "CRYSTALS 9/10",
        "CRYSTALS 10/10",
    };

    private static readonly Vector3 PlayerRigEuler = new(0.0f, 1.5707963f, 0.0f);
    private static readonly Vector3 CrystalScale = new(0.55f, 0.85f, 0.55f);
    private static readonly Vector3 GateScale = new(0.6f, 3.0f, 2.2f);
    private static readonly Vector3 CameraEuler = new(-0.28f, 0.0f, 0.0f);
    private static readonly IInputState EmptyInput = new EmptyInputState();

    private readonly PhysicsWorld _physics = new();
    private readonly List<TriggerEvent> _triggerEvents = new(16);
    private readonly EntityGuid[] _syncGuids = new EntityGuid[3 + RuinsAdventureLevel.TotalCrystals];
    private readonly TransformData[] _syncTransforms = new TransformData[3 + RuinsAdventureLevel.TotalCrystals];
    private readonly bool[] _collected = new bool[RuinsAdventureLevel.TotalCrystals];
    private readonly float[] _spinPhases = new float[RuinsAdventureLevel.TotalCrystals];
    private readonly Vector3[] _crystalBasePositions = new Vector3[RuinsAdventureLevel.TotalCrystals];
    private readonly string? _audioRootOverride;
    private readonly string? _uiRootOverride;
    private readonly string? _animationPackageOverride;
    private readonly string? _vfxPackageOverride;
    private LoadedVfxPackage? _vfxPackage;
    private VfxInstanceHandle _playerTrailInstance = VfxInstanceHandle.Invalid;
    private readonly AnimatorHost _heroAnimator = new();
    private readonly List<string> _heroVisitedStates = new(16);
    private readonly List<(ulong Tick, int Payload)> _footstepEventLog = new(64);
    private LoadedAnimationPackageBinding? _heroAnimBinding;
    private LoadedAnimationPackageBinding? _guardianAnimBinding;
    private AnimationParamId _pHeroSpeed;
    private AnimationParamId _pHeroGrounded;
    private bool _hasHeroSpeedParam;
    private bool _hasHeroGroundedParam;
    private bool _heroCelebrateTriggered;
    private bool _heroPropAttached;
    private ulong _gameplayTick;
    private readonly UiInputAdapter _uiInput = new();
    private readonly UiFontRegistry _uiFonts = new();
    private readonly UiDataContext _uiData = new();
    private readonly Dictionary<string, UiDocument> _uiDocs = new(StringComparer.Ordinal);
    private UiProjectCatalog? _uiCatalog;
    private UiAssetTextureResolver? _uiTextures;
    private UiInstance? _activeUi;
    private ulong _uiFrame;
    private UiPortId _pCrystalsLabel = UiPortId.Invalid;
    private UiPortId _pProgress = UiPortId.Invalid;
    private UiPortId _pStatusLabel = UiPortId.Invalid;
    private UiPortId _pVictorySummary = UiPortId.Invalid;

    private CharacterController _controller = new(Vector3.Zero);
    private EntityGuid _activeCheckpointEntity;
    private MenuScreen _titleMenu = new("RUINS ADVENTURE", "COLLECT 10 CRYSTALS TO UNLOCK EXIT", new MenuButton("start", "START"), new MenuButton("quit", "QUIT"));
    private MenuScreen _pauseMenu = new("PAUSED", "ESC TO RESUME", new MenuButton("resume", "RESUME"), new MenuButton("restart", "RESTART"), new MenuButton("save_quit", "SAVE AND QUIT"));
    private MenuScreen _victoryMenu = new("VICTORY!", "RUINS CLEARED", new MenuButton("play_again", "PLAY AGAIN"), new MenuButton("title", "TITLE"));

    private AudioClipId _pickupClip;
    private AudioClipId _jumpClip;
    private AudioClipId _bgmClip;
    private SaveData? _pendingRestore;
    private bool _syncWorldNodes;
    private bool _lockedExitHint;
    private bool _expectCleanRestart;

    public RuinsAdventureModule(
        string? audioRootDirectory = null,
        string? uiRootDirectory = null,
        string? animationPackageDirectory = null,
        string? vfxPackageDirectory = null)
    {
        _audioRootOverride = audioRootDirectory;
        _uiRootOverride = uiRootDirectory;
        _animationPackageOverride = animationPackageDirectory;
        _vfxPackageOverride = vfxPackageDirectory;
        _syncGuids[0] = RuinsAdventureLevel.PlayerEntity;
        _syncGuids[1] = RuinsAdventureLevel.ExitGateEntity;
        _syncGuids[2] = RuinsAdventureLevel.CameraEntity;
        for (int i = 0; i < RuinsAdventureLevel.TotalCrystals; ++i)
            _syncGuids[3 + i] = RuinsAdventureLevel.CrystalEntities[i];
    }

    public AdventureScreen Screen { get; private set; } = AdventureScreen.Title;
    public int CrystalsCollected { get; private set; }
    public int RetryCount { get; private set; }
    public string CheckpointId { get; private set; } = "checkpoint_a";
    public float GateOpenProgress { get; private set; }
    public double PlayTimeSeconds { get; private set; }
    public Vector3 PlayerPosition => _controller.Position;
    public Vector3 LastRespawnTarget { get; private set; }
    public int VictoriesCount { get; private set; }
    public int CleanRestartsCount { get; private set; }
    public int RestoredFromSaveCount { get; private set; }
    public bool HasSaveSlot { get; private set; }
    public bool UsingManagedUi => _uiCatalog is not null;
    public UiInstance? ActiveUiInstance => _activeUi;
    public int ActiveUiTextureCount => _uiTextures?.ActiveTextureCount ?? 0;
    public int UiDisposedCount { get; private set; }
    public string UiLocale { get; private set; } = "en";
    public bool HeroAnimationPackageLoaded => _heroAnimBinding is not null;
    public bool GuardianAnimationPackageLoaded => _guardianAnimBinding is not null;
    public string ActiveHeroAnimationState { get; private set; } = string.Empty;
    public string ActiveGuardianAnimationState { get; private set; } = string.Empty;
    public int HeroOverlayTriggeredCount { get; private set; }
    public bool HeroPropAttached => _heroPropAttached;
    public int HeroPropAttachCount { get; private set; }
    public bool FootstepVfxLoaded { get; private set; }
    public int FootstepEventCount { get; private set; }
    public int FootstepVfxTriggeredCount { get; private set; }
    public int TotalFootstepEventCount { get; private set; }
    public int TotalFootstepVfxTriggeredCount { get; private set; }
    public AnimationRuntimeStats LastAnimationStats { get; private set; }
    public IReadOnlyList<(ulong Tick, int Payload)> FootstepEventLog => _footstepEventLog;
    public IReadOnlyList<string> HeroAnimationVisitedStates => _heroVisitedStates;
    public bool VfxPackageLoaded => _vfxPackage is not null;
    public int VfxLoadedEffectCount => _vfxPackage?.EffectCount ?? 0;
    public int VfxBurstTriggerCount { get; private set; }
    public bool VfxPlayerTrailActive => _playerTrailInstance.IsValid;

    public void SetUiLocale(string locale)
    {
        UiLocale = locale;
        _activeUi?.SetLocale(locale);
    }

    public static InputActionMap CreateDefaultInputActions() =>
        new InputActionMap()
            .BindAction("Pause", KeyCode.Escape)
            .BindAction("Jump", KeyCode.Space)
            .BindAxis2D("Move", KeyCode.A, KeyCode.D, KeyCode.S, KeyCode.W)
            .BindAxis2D("Move", KeyCode.LeftArrow, KeyCode.RightArrow, KeyCode.DownArrow, KeyCode.UpArrow);

    public void OnStart(IGameContext context)
    {
        Atlantis.Generated.AtlantisGeneratedComponents.VerifyAllLayouts();
        LoadUiAssets(context);
        LoadAudioAssets(context);
        LoadAnimationPackage();
        LoadVfxPackage(context);

        if (context.Scenes.CurrentSceneGuid == RuinsAdventureLevel.RuinsLevelSceneGuid)
        {
            InitializeLevel(context, restore: null);
        }
        else
        {
            EnterTitleScreen(context);
        }
    }

    public void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition)
    {
        if (transition.CurrentSceneGuid == RuinsAdventureLevel.TitleSceneGuid)
        {
            EnterTitleScreen(context);
            return;
        }

        if (transition.CurrentSceneGuid == RuinsAdventureLevel.RuinsLevelSceneGuid)
        {
            SaveData? restore = _pendingRestore;
            _pendingRestore = null;
            if (_expectCleanRestart)
            {
                _expectCleanRestart = false;
                CleanRestartsCount++;
            }
            InitializeLevel(context, restore);
        }
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        switch (Screen)
        {
            case AdventureScreen.Title:
                TickTitleMenu(context);
                break;
            case AdventureScreen.Playing:
                TickPlaying(context, fixedDeltaTime);
                break;
            case AdventureScreen.Paused:
                TickPauseMenu(context);
                break;
            case AdventureScreen.Victory:
                TickVictoryMenu(context);
                break;
        }
    }

    public void OnShutdown(IGameContext context)
    {
        StopPlayerTrail(context, VfxStopMode.Kill);
        context.Vfx.ClearAll();
        _vfxPackage?.Dispose();
        _vfxPackage = null;
        DetachHeroProp(context);
        _heroAnimator.Shutdown();
        DisposeActiveUi(context);
        _uiTextures?.Dispose();
        _uiTextures = null;
        context.Audio.StopBgm();
        if (_bgmClip.IsValid) context.Audio.Unload(_bgmClip);
        if (_jumpClip.IsValid) context.Audio.Unload(_jumpClip);
        if (_pickupClip.IsValid) context.Audio.Unload(_pickupClip);
        _bgmClip = default;
        _jumpClip = default;
        _pickupClip = default;
    }

    private void LoadAudioAssets(IGameContext context)
    {
        context.Audio.SetBusVolume(AudioBus.Master, 0.25f);
        context.Audio.SetBusVolume(AudioBus.Sfx, 0.8f);
        context.Audio.SetBusVolume(AudioBus.Bgm, 0.35f);

        _pickupClip = TryLoadClip(context, "pickup.wav");
        _jumpClip = TryLoadClip(context, "jump.wav");
        _bgmClip = TryLoadClip(context, "bgm_loop.wav");
        if (_bgmClip.IsValid) context.Audio.PlayBgm(_bgmClip, loop: true, volume: 0.35f);
    }

    private AudioClipId TryLoadClip(IGameContext context, string fileName)
    {
        string? resolved = ResolveAudioPath(fileName);
        if (resolved is null) return default;
        return context.Audio.LoadWav(resolved);
    }

    private string? ResolveAudioPath(string fileName)
    {
        if (!string.IsNullOrWhiteSpace(_audioRootOverride))
        {
            string p = Path.Combine(_audioRootOverride, fileName);
            if (File.Exists(p)) return p;
        }
        string basePath = Path.Combine(AppContext.BaseDirectory, "assets", "audio", fileName);
        if (File.Exists(basePath)) return basePath;
        string cwdPath = Path.Combine(Directory.GetCurrentDirectory(), "assets", "audio", fileName);
        if (File.Exists(cwdPath)) return cwdPath;
        return null;
    }

    private string? ResolveUiDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_uiRootOverride) && Directory.Exists(_uiRootOverride)) return _uiRootOverride;
        if (!string.IsNullOrWhiteSpace(_audioRootOverride))
        {
            string sibling = Path.GetFullPath(Path.Combine(_audioRootOverride, "..", "ui"));
            if (Directory.Exists(sibling)) return sibling;
        }
        string packagedPath = Path.Combine(AppContext.BaseDirectory, "cooked", "ui_package");
        if (Directory.Exists(packagedPath)) return packagedPath;
        string basePath = Path.Combine(AppContext.BaseDirectory, "assets", "ui");
        if (Directory.Exists(basePath)) return basePath;
        string cwdPackaged = Path.Combine(Directory.GetCurrentDirectory(), "cooked", "ui_package");
        if (Directory.Exists(cwdPackaged)) return cwdPackaged;
        string cwdPath = Path.Combine(Directory.GetCurrentDirectory(), "assets", "ui");
        if (Directory.Exists(cwdPath)) return cwdPath;
        return null;
    }

    private string? ResolveAnimationPackageDirectory()
    {
        static bool HasManifest(string dir) => File.Exists(Path.Combine(dir, "anim_package.manifest.json"));
        if (!string.IsNullOrWhiteSpace(_animationPackageOverride) && HasManifest(_animationPackageOverride))
            return _animationPackageOverride;
        if (!string.IsNullOrWhiteSpace(_audioRootOverride))
        {
            string sibling = Path.GetFullPath(Path.Combine(_audioRootOverride, "..", "animations"));
            if (HasManifest(sibling)) return sibling;
        }
        string packagedPath = Path.Combine(AppContext.BaseDirectory, "cooked", "anim_package");
        if (HasManifest(packagedPath)) return packagedPath;
        string basePath = Path.Combine(AppContext.BaseDirectory, "assets", "animations");
        if (HasManifest(basePath)) return basePath;
        string cwdPackaged = Path.Combine(Directory.GetCurrentDirectory(), "cooked", "anim_package");
        if (HasManifest(cwdPackaged)) return cwdPackaged;
        string cwdPath = Path.Combine(Directory.GetCurrentDirectory(), "assets", "animations");
        if (HasManifest(cwdPath)) return cwdPath;
        return null;
    }

    private void LoadAnimationPackage()
    {
        string? animDir = ResolveAnimationPackageDirectory();
        if (animDir is null) return;
        _heroAnimBinding = AnimationGraphLoader.LoadPackageBinding(animDir, RuinsAdventureLevel.HeroAnimationBindingId);
        _hasHeroSpeedParam = _heroAnimBinding.Graph.TryGetParameter("Speed", out _pHeroSpeed);
        _hasHeroGroundedParam = _heroAnimBinding.Graph.TryGetParameter("Grounded", out _pHeroGrounded);
        try
        {
            _guardianAnimBinding = AnimationGraphLoader.LoadPackageBinding(animDir, RuinsAdventureLevel.GuardianAnimationBindingId);
        }
        catch (KeyNotFoundException)
        {
            _guardianAnimBinding = null;
        }
    }

    private void DetachHeroProp(IGameContext context)
    {
        if (!_heroPropAttached) return;
        _heroPropAttached = false;
        if (_heroAnimBinding is not null && context.Animations is IAnimationLayerView layerView)
        {
            try { layerView.AttachEntityToSocket(_heroAnimBinding.EntityGuid, null, RuinsAdventureLevel.PlayerPropEntity); }
            catch { }
        }
    }

    private void LoadVfxPackage(IGameContext context)
    {
        _vfxPackage?.Dispose();
        _vfxPackage = null;
        string? siblingRoot = !string.IsNullOrWhiteSpace(_audioRootOverride)
            ? Path.GetFullPath(Path.Combine(_audioRootOverride, "..", ".."))
            : null;
        string? vfxDir = VfxPackageLoader.TryFindPackageDirectory(
            _vfxPackageOverride,
            AppContext.BaseDirectory,
            Directory.GetCurrentDirectory(),
            siblingRoot);
        if (vfxDir is null) return;
        VfxPackageLoader.TryLoadAndRegister(context.Vfx, vfxDir, out _vfxPackage);
        FootstepVfxLoaded = _vfxPackage is not null && _vfxPackage.TryGetProgram(RuinsAdventureLevel.VfxFootstepDustId, out _);
    }

    private void StartPlayerTrail(IGameContext context)
    {
        StopPlayerTrail(context, VfxStopMode.Kill);
        if (_vfxPackage is null || !context.World.Exists(RuinsAdventureLevel.PlayerEntity)) return;
        _playerTrailInstance = _vfxPackage.PlayAttachedLooping(
            RuinsAdventureLevel.VfxPlayerTrailId,
            RuinsAdventureLevel.PlayerEntity,
            localOffset: new Vector3(0.0f, 0.45f, 0.0f),
            scale: 1.0f,
            followRotation: false,
            autoDrainOnDestroy: true);
    }

    private void StopPlayerTrail(IGameContext context, VfxStopMode mode)
    {
        if (!_playerTrailInstance.IsValid) return;
        context.Vfx.DetachFromEntity(_playerTrailInstance);
        context.Vfx.Stop(_playerTrailInstance, mode);
        _playerTrailInstance = VfxInstanceHandle.Invalid;
    }

    private void TriggerVfxOneShot(string effectId, Vector3 position)
    {
        if (_vfxPackage is null) return;
        VfxInstanceHandle inst = _vfxPackage.PlayOneShot(effectId, position, Vector3.UnitY);
        if (inst.IsValid) VfxBurstTriggerCount++;
    }

    private void LoadUiAssets(IGameContext context)
    {
        string? uiDir = ResolveUiDirectory();
        if (uiDir is null) return;
        var (cat, _) = UiProjectCatalog.LoadFromDirectory(uiDir);
        if (cat is null) return;
        _uiCatalog = cat;
        _uiTextures?.Dispose();
        _uiTextures = new UiAssetTextureResolver(context.Ui, cat, uiDir);
        _uiDocs.Clear();
        foreach (string name in new[] { "title_menu.ui.json", "gameplay_hud.ui.json", "pause_menu.ui.json", "victory_menu.ui.json" })
        {
            string full = Path.Combine(uiDir, name);
            if (!File.Exists(full)) continue;
            UiParseResult parsed = UiDocumentCodec.Parse(File.ReadAllText(full, Encoding.UTF8));
            if (parsed.Document is not null) _uiDocs[name] = parsed.Document;
        }
        _pCrystalsLabel = _uiData.RegisterPort("ruins.crystalsLabel", UiPropKind.String);
        _pProgress = _uiData.RegisterPort("ruins.progress", UiPropKind.Double);
        _pStatusLabel = _uiData.RegisterPort("ruins.statusLabel", UiPropKind.String);
        _pVictorySummary = _uiData.RegisterPort("ruins.victorySummary", UiPropKind.String);
    }

    private void DisposeActiveUi(IGameContext context)
    {
        if (_activeUi is null) return;
        _activeUi.Dispose();
        _activeUi = null;
        UiDisposedCount++;
        context.Ui.Clear();
    }

    private bool ActivateUiScreen(IGameContext context, string fileName, string? controllerName = null, string? controllerPage = null)
    {
        DisposeActiveUi(context);
        if (_uiCatalog is null || !_uiDocs.TryGetValue(fileName, out UiDocument? doc)) return false;
        UiFontRegistry fonts = _uiCatalog.HasBakedFonts ? _uiCatalog.Fonts : _uiFonts;
        _activeUi = new UiInstance(doc, fonts, _uiTextures, _uiCatalog, _uiData, UiLocale);
        _activeUi.AttachViewport(Math.Max(1u, context.Ui.ViewportWidth), Math.Max(1u, context.Ui.ViewportHeight), context.Ui.SafeArea);
        if (controllerName is not null && controllerPage is not null)
            _activeUi.SetControllerPage(controllerName, controllerPage);
        _activeUi.UpdateLayout();
        _activeUi.EnsureInitialFocus();
        context.Hud.Clear();
        context.Ui.Submit(_activeUi.BuildBatches());
        return true;
    }

    private string? StepMenuUi(IGameContext context)
    {
        if (_activeUi is null) return null;
        context.Hud.Clear();
        _activeUi.AttachViewport(Math.Max(1u, context.Ui.ViewportWidth), Math.Max(1u, context.Ui.ViewportHeight), context.Ui.SafeArea);
        UiInputSnapshot snap = _uiInput.Capture(context.Input, includeWasdNavigation: true);
        _activeUi.ProcessInput(in snap, ++_uiFrame);
        string? action = null;
        while (_activeUi.Actions.TryDequeue(out UiActionEvent ev))
            action ??= ev.ActionId;
        context.Ui.Submit(_activeUi.BuildBatches());
        return action;
    }

    private void EnterTitleScreen(IGameContext context)
    {
        StopPlayerTrail(context, VfxStopMode.Kill);
        context.Vfx.ClearAll();
        DetachHeroProp(context);
        _heroAnimator.ResetForSceneTransition();
        ActiveHeroAnimationState = string.Empty;
        ActiveGuardianAnimationState = string.Empty;
        Screen = AdventureScreen.Title;
        _syncWorldNodes = false;
        HasSaveSlot = context.Saves.Exists(RuinsAdventureLevel.SaveSlotName);
        if (ActivateUiScreen(context, "title_menu.ui.json", "saveState", HasSaveSlot ? "hasSave" : "noSave"))
            return;

        _titleMenu = HasSaveSlot
            ? new MenuScreen("RUINS ADVENTURE", "COLLECT 10 CRYSTALS TO UNLOCK EXIT",
                new MenuButton("start", "START"),
                new MenuButton("continue", "CONTINUE"),
                new MenuButton("quit", "QUIT"))
            : new MenuScreen("RUINS ADVENTURE", "COLLECT 10 CRYSTALS TO UNLOCK EXIT",
                new MenuButton("start", "START"),
                new MenuButton("quit", "QUIT"));
        _titleMenu.SelectedIndex = 0;
        context.Hud.Clear();
        _ = _titleMenu.UpdateAndDraw(context.Hud, EmptyInput);
    }

    private static Vector3 ResolveRespawn(IGameContext context, EntityGuid checkpoint)
    {
        if (!context.Components.TryGet(checkpoint, out CheckpointConfig config))
            throw new InvalidOperationException($"Missing CheckpointConfig on {checkpoint}");
        TransformData anchor = context.World.GetTransform(checkpoint);
        return anchor.Position + config.RespawnOffset;
    }

    private void InitializeLevel(IGameContext context, SaveData? restore)
    {
        _physics.Clear();
        _physics.SyncFromScene(context.World, context.Components, RuinsAdventureLevel.ResolveTriggerTag);
        Array.Clear(_collected);
        for (int i = 0; i < RuinsAdventureLevel.TotalCrystals; ++i) _spinPhases[i] = 0.4f + i * 0.25f;

        // Derive runtime checkpoint positions strictly from scene-bound CheckpointConfig + World Transform (Spec 0218 R6).
        var checkpointsByIndex = new SortedDictionary<int, (EntityGuid Entity, Vector3 SpawnPos)>();
        context.Components.ForEach<CheckpointConfig>((EntityGuid entity, ref CheckpointConfig cfg) =>
        {
            if (checkpointsByIndex.ContainsKey(cfg.Index))
                throw new InvalidOperationException($"Duplicate CheckpointConfig.Index {cfg.Index} on {entity}.");
            checkpointsByIndex[cfg.Index] = (entity, ResolveRespawn(context, entity));
        });
        if (!checkpointsByIndex.TryGetValue(0, out var startCp) || !checkpointsByIndex.TryGetValue(1, out var plazaCp))
            throw new InvalidOperationException("RuinsAdventure requires scene-bound CheckpointConfig for Index 0 and Index 1.");

        EntityGuid activeCpEntity = startCp.Entity;
        Vector3 spawnPos = startCp.SpawnPos;
        Vector3 checkpointPos = startCp.SpawnPos;
        int checkpointIdx = 0;
        CheckpointId = "checkpoint_a";
        CrystalsCollected = 0;
        RetryCount = 0;
        PlayTimeSeconds = 0.0;
        GateOpenProgress = 0.0f;
        _lockedExitHint = false;

        if (restore is not null)
        {
            RestoredFromSaveCount++;
            PlayTimeSeconds = restore.PlayTimeSeconds;
            if (restore.TryGetInt("retries", out long savedRetries) && savedRetries >= 0) RetryCount = (int)savedRetries;
            if (restore.CheckpointId == "checkpoint_b")
            {
                checkpointIdx = 1;
                activeCpEntity = plazaCp.Entity;
                checkpointPos = plazaCp.SpawnPos;
                CheckpointId = "checkpoint_b";
            }
            spawnPos = restore.TryGetVector("player_pos", out Vector3 savedPos) ? savedPos : checkpointPos;
            for (int i = 0; i < RuinsAdventureLevel.TotalCrystals; ++i)
            {
                if (restore.HasCollectedEntity(RuinsAdventureLevel.CrystalEntities[i]))
                {
                    _collected[i] = true;
                    CrystalsCollected++;
                }
            }
            if (CrystalsCollected >= RuinsAdventureLevel.TotalCrystals) GateOpenProgress = 1.0f;
        }

        _activeCheckpointEntity = activeCpEntity;
        context.Components.Set(RuinsAdventureLevel.PlayerEntity, new AdventureProgress
        {
            ActiveCheckpoint = checkpointPos,
            CrystalsCollected = CrystalsCollected,
            RetryCount = RetryCount,
            CheckpointIndex = checkpointIdx,
            GateOpen = GateOpenProgress >= 1.0f ? (byte)1 : (byte)0,
            LastGrounded = 1,
        });
        foreach (var kv in checkpointsByIndex)
        {
            context.Components.Set(kv.Value.Entity, new AdventureCheckpoint
            {
                SpawnPosition = kv.Value.SpawnPos,
                Index = kv.Key,
            });
        }
        for (int i = 0; i < RuinsAdventureLevel.TotalCrystals; ++i)
        {
            EntityGuid crystalEntity = RuinsAdventureLevel.CrystalEntities[i];
            _crystalBasePositions[i] = context.World.Exists(crystalEntity)
                ? context.World.GetTransform(crystalEntity).Position
                : new Vector3(0.0f, RuinsAdventureLevel.CrystalY, 0.0f);
            context.Components.Set(crystalEntity, new AdventureCrystal
            {
                Index = i,
                Collected = _collected[i] ? (byte)1 : (byte)0,
                SpinPhase = _spinPhases[i],
            });
            if (context.World.Exists(crystalEntity))
                context.Commands.SetActive(crystalEntity, !_collected[i]);
        }

        _controller = new CharacterController(spawnPos);
        _syncWorldNodes = context.World.Exists(RuinsAdventureLevel.PlayerEntity) &&
                          context.World.Exists(RuinsAdventureLevel.ExitGateEntity) &&
                          context.World.Exists(RuinsAdventureLevel.CameraEntity);

        // Attach compiled animation package onto decoupled visual children without touching physics or ExitGate single-writer logic.
        DetachHeroProp(context);
        _heroAnimator.ResetForSceneTransition();
        _heroVisitedStates.Clear();
        _footstepEventLog.Clear();
        FootstepEventCount = 0;
        FootstepVfxTriggeredCount = 0;
        _gameplayTick = 0;
        ActiveHeroAnimationState = string.Empty;
        ActiveGuardianAnimationState = string.Empty;
        _heroCelebrateTriggered = CrystalsCollected >= RuinsAdventureLevel.TotalCrystals;
        if (_heroAnimBinding is not null && context.World.Exists(_heroAnimBinding.EntityGuid))
        {
            _heroAnimBinding.AttachAndApplyDefaults(_heroAnimator);
            ActiveHeroAnimationState = _heroAnimBinding.Graph.States[_heroAnimBinding.Graph.DefaultStateIndex].Name;
        }
        if (_guardianAnimBinding is not null && context.World.Exists(_guardianAnimBinding.EntityGuid))
        {
            _guardianAnimBinding.AttachAndApplyDefaults(_heroAnimator);
            ActiveGuardianAnimationState = _guardianAnimBinding.Graph.States[_guardianAnimBinding.Graph.DefaultStateIndex].Name;
        }

        Screen = AdventureScreen.Playing;
        SyncLevelTransforms(context);
        StopPlayerTrail(context, VfxStopMode.Kill);
        context.Vfx.ClearAll();
        StartPlayerTrail(context);
        ActivateUiScreen(context, "gameplay_hud.ui.json");
        DrawGameplayHud(context);
    }

    private void TickTitleMenu(IGameContext context)
    {
        string? choice;
        if (_activeUi is not null)
        {
            string? act = StepMenuUi(context);
            choice = act switch { "menu.start" => "start", "menu.continue" => "continue", "menu.quit" => "quit", _ => null };
        }
        else
        {
            context.Hud.Clear();
            choice = _titleMenu.UpdateAndDraw(context.Hud, context.Input);
        }
        if (choice == "start")
        {
            _pendingRestore = null;
            context.Scenes.LoadScene(RuinsAdventureLevel.RuinsLevelSceneGuid);
        }
        else if (choice == "continue")
        {
            SaveLoadResult loaded = context.Saves.Load(RuinsAdventureLevel.SaveSlotName, allowBackupFallback: true);
            if (loaded.Succeeded && loaded.Data is not null)
            {
                _pendingRestore = loaded.Data;
                AssetGuid target = context.Scenes.HasScene(loaded.Data.SceneGuid)
                    ? loaded.Data.SceneGuid
                    : RuinsAdventureLevel.RuinsLevelSceneGuid;
                context.Scenes.LoadScene(target);
            }
        }
        else if (choice == "quit")
        {
            context.RequestExit();
        }
    }

    private void TickPlaying(IGameContext context, float fixedDeltaTime)
    {
        if (context.Actions.WasActionJustPressed("Pause"))
        {
            Screen = AdventureScreen.Paused;
            if (ActivateUiScreen(context, "pause_menu.ui.json")) return;
            _pauseMenu.SelectedIndex = 0;
            context.Hud.Clear();
            _ = _pauseMenu.UpdateAndDraw(context.Hud, EmptyInput);
            return;
        }

        PlayTimeSeconds += fixedDeltaTime;
        _physics.SyncFromScene(context.World, context.Components, RuinsAdventureLevel.ResolveTriggerTag);
        Vector2 move = context.Actions.ReadAxis2D("Move");
        bool jumpPressed = context.Actions.WasActionJustPressed("Jump");
        bool jumpHeld = context.Actions.IsActionPressed("Jump");
        bool wasGrounded = _controller.IsGrounded;
        CharacterMoveResult step = _controller.Step(_physics, move, jumpPressed, jumpHeld, fixedDeltaTime);
        if (wasGrounded && !step.IsGrounded && step.Velocity.Y > 0.1f && _jumpClip.IsValid)
            context.Audio.PlaySfx(_jumpClip, volume: 0.7f, pitch: 1.0f);

        context.Components.TryGet(RuinsAdventureLevel.PlayerEntity, out AdventureProgress progress);
        progress.LastGrounded = step.IsGrounded ? (byte)1 : (byte)0;
        _lockedExitHint = false;

        Aabb actorBounds = _controller.GetBounds();
        _physics.EvaluateTriggers(RuinsAdventureLevel.PlayerEntity, in actorBounds, PhysicsLayers.Player, _triggerEvents);

        bool wonThisTick = false;
        for (int i = 0; i < _triggerEvents.Count; ++i)
        {
            TriggerEvent ev = _triggerEvents[i];
            if (ev.Tag == "Checkpoint" && ev.Kind == TriggerEventKind.Enter &&
                context.Components.TryGet(ev.TriggerEntity, out AdventureCheckpoint cp) &&
                cp.Index >= progress.CheckpointIndex)
            {
                bool advancedCheckpoint = cp.Index > progress.CheckpointIndex;
                progress.CheckpointIndex = cp.Index;
                progress.ActiveCheckpoint = ResolveRespawn(context, ev.TriggerEntity);
                _activeCheckpointEntity = ev.TriggerEntity;
                CheckpointId = cp.Index == 0 ? "checkpoint_a" : "checkpoint_b";
                if (advancedCheckpoint)
                    TriggerVfxOneShot(RuinsAdventureLevel.VfxCheckpointActivateId, progress.ActiveCheckpoint);
            }
            else if (ev.Tag == "Hazard" && ev.Kind == TriggerEventKind.Enter)
            {
                progress.RetryCount++;
                RetryCount = progress.RetryCount;
                Vector3 respawn = ResolveRespawn(context, _activeCheckpointEntity);
                progress.ActiveCheckpoint = respawn;
                LastRespawnTarget = respawn;
                context.LogInfo(string.Format(CultureInfo.InvariantCulture,
                    "[RuinsAdventure] Respawn checkpoint={0} target=({1:G},{2:G},{3:G})",
                    CheckpointId, respawn.X, respawn.Y, respawn.Z));
                _controller.Teleport(respawn);
                TriggerVfxOneShot(RuinsAdventureLevel.VfxHazardRespawnId, respawn);
            }
            else if (ev.Tag == "Crystal" && ev.Kind == TriggerEventKind.Enter &&
                     context.Components.TryGet(ev.TriggerEntity, out AdventureCrystal crystal) &&
                     crystal.Collected == 0)
            {
                crystal.Collected = 1;
                _collected[crystal.Index] = true;
                context.Components.Set(ev.TriggerEntity, in crystal);
                context.Commands.SetActive(ev.TriggerEntity, false);
                progress.CrystalsCollected++;
                CrystalsCollected = progress.CrystalsCollected;
                if (_pickupClip.IsValid) context.Audio.PlaySfx(_pickupClip, volume: 0.85f, pitch: 1.0f);
                TriggerVfxOneShot(RuinsAdventureLevel.VfxCrystalPickupId, _crystalBasePositions[crystal.Index]);
            }
            else if (ev.Tag == "Exit" && ev.Kind is TriggerEventKind.Enter or TriggerEventKind.Stay)
            {
                if (progress.CrystalsCollected >= RuinsAdventureLevel.TotalCrystals)
                {
                    wonThisTick = true;
                }
                else
                {
                    _lockedExitHint = true;
                }
            }
        }

        // Open exit gate deterministically once all 10 crystals are collected.
        if (CrystalsCollected >= RuinsAdventureLevel.TotalCrystals && GateOpenProgress < 1.0f)
        {
            GateOpenProgress = MathF.Min(1.0f, GateOpenProgress + fixedDeltaTime / RuinsAdventureLevel.GateOpenDurationSeconds);
            progress.GateOpen = GateOpenProgress >= 1.0f ? (byte)1 : (byte)0;
        }

        for (int i = 0; i < RuinsAdventureLevel.TotalCrystals; ++i)
        {
            if (!_collected[i]) _spinPhases[i] += 1.6f * fixedDeltaTime;
        }

        context.Components.Set(RuinsAdventureLevel.PlayerEntity, in progress);
        SyncLevelTransforms(context);
        StepHeroAnimation(context, in step, fixedDeltaTime);

        if (wonThisTick)
        {
            VictoriesCount++;
            StopPlayerTrail(context, VfxStopMode.Drain);
            TriggerVfxOneShot(RuinsAdventureLevel.VfxVictoryFireworksId, new Vector3(37.5f, 2.0f, 0.0f));
            Screen = AdventureScreen.Victory;
            string summary = string.Format(CultureInfo.InvariantCulture, "TIME {0:F1}S  RETRIES {1}", PlayTimeSeconds, RetryCount);
            if (_uiCatalog is not null)
            {
                _uiData.SetString(_pVictorySummary, summary);
                if (ActivateUiScreen(context, "victory_menu.ui.json")) return;
            }
            _victoryMenu = new MenuScreen("VICTORY!", summary,
                new MenuButton("play_again", "PLAY AGAIN"),
                new MenuButton("title", "TITLE"));
            _victoryMenu.SelectedIndex = 0;
            context.Hud.Clear();
            _ = _victoryMenu.UpdateAndDraw(context.Hud, EmptyInput);
            return;
        }

        DrawGameplayHud(context);
    }

    private void TickPauseMenu(IGameContext context)
    {
        if (context.Actions.WasActionJustPressed("Pause"))
        {
            Screen = AdventureScreen.Playing;
            ActivateUiScreen(context, "gameplay_hud.ui.json");
            DrawGameplayHud(context);
            return;
        }

        string? choice;
        if (_activeUi is not null)
        {
            string? act = StepMenuUi(context);
            choice = act switch { "menu.resume" => "resume", "menu.restart" => "restart", "menu.save_quit" => "save_quit", _ => null };
        }
        else
        {
            context.Hud.Clear();
            choice = _pauseMenu.UpdateAndDraw(context.Hud, context.Input);
        }
        if (choice == "resume")
        {
            Screen = AdventureScreen.Playing;
            ActivateUiScreen(context, "gameplay_hud.ui.json");
            DrawGameplayHud(context);
        }
        else if (choice == "restart")
        {
            _pendingRestore = null;
            _expectCleanRestart = true;
            context.Scenes.ReloadCurrentScene();
        }
        else if (choice == "save_quit")
        {
            SaveCurrentProgress(context);
            context.Scenes.LoadScene(RuinsAdventureLevel.TitleSceneGuid);
        }
    }

    private void TickVictoryMenu(IGameContext context)
    {
        string? choice;
        if (_activeUi is not null)
        {
            string? act = StepMenuUi(context);
            choice = act switch { "menu.play_again" => "play_again", "menu.title" => "title", _ => null };
        }
        else
        {
            context.Hud.Clear();
            choice = _victoryMenu.UpdateAndDraw(context.Hud, context.Input);
        }
        if (choice == "play_again")
        {
            context.Saves.Delete(RuinsAdventureLevel.SaveSlotName);
            HasSaveSlot = false;
            _pendingRestore = null;
            _expectCleanRestart = true;
            context.Scenes.ReloadCurrentScene();
        }
        else if (choice == "title")
        {
            context.Scenes.LoadScene(RuinsAdventureLevel.TitleSceneGuid);
        }
    }

    private void SaveCurrentProgress(IGameContext context)
    {
        var save = new SaveData(RuinsAdventureLevel.RuinsLevelSceneGuid, gameVersion: 1)
        {
            CheckpointId = CheckpointId,
            PlayTimeSeconds = PlayTimeSeconds,
        };
        save.SetInt("retries", RetryCount);
        save.SetVector("player_pos", _controller.Position);
        for (int i = 0; i < RuinsAdventureLevel.TotalCrystals; ++i)
        {
            if (_collected[i]) save.AddCollectedEntity(RuinsAdventureLevel.CrystalEntities[i]);
        }
        _ = context.Saves.Save(RuinsAdventureLevel.SaveSlotName, save);
        HasSaveSlot = true;
    }

    private void SyncLevelTransforms(IGameContext context)
    {
        if (!_syncWorldNodes) return;
        Vector3 feet = _controller.Position;
        _syncTransforms[0] = new TransformData(feet, PlayerRigEuler, Vector3.One);

        float t = GateOpenProgress * GateOpenProgress * (3.0f - 2.0f * GateOpenProgress);
        float gateY = RuinsAdventureLevel.GateClosedY + (RuinsAdventureLevel.GateOpenY - RuinsAdventureLevel.GateClosedY) * t;
        _syncTransforms[1] = new TransformData(new Vector3(37.5f, gateY, 0.0f), Vector3.Zero, GateScale);
        _syncTransforms[2] = new TransformData(new Vector3(feet.X + 1.5f, 4.0f, 10.5f), CameraEuler, Vector3.One);

        for (int i = 0; i < RuinsAdventureLevel.TotalCrystals; ++i)
        {
            _syncTransforms[3 + i] = new TransformData(
                _crystalBasePositions[i],
                new Vector3(0.0f, _spinPhases[i], 0.0f),
                CrystalScale);
        }
        context.World.SetTransforms(_syncGuids, _syncTransforms);
    }

    private void StepHeroAnimation(IGameContext context, in CharacterMoveResult step, float fixedDeltaTime)
    {
        ulong tick = _gameplayTick++;
        if (_heroAnimBinding is null || _heroAnimator.Count == 0) return;
        EntityGuid heroVisual = _heroAnimBinding.EntityGuid;
        if (_hasHeroSpeedParam) _heroAnimator.SetFloat(heroVisual, _pHeroSpeed, MathF.Abs(step.Velocity.X));
        if (_hasHeroGroundedParam) _heroAnimator.SetBool(heroVisual, _pHeroGrounded, step.IsGrounded);
        if (!_heroCelebrateTriggered && CrystalsCollected >= RuinsAdventureLevel.TotalCrystals)
        {
            _heroCelebrateTriggered = true;
            if (_heroAnimator.TryPlayOverlaySlot(heroVisual, new AnimationOverlayPlayRequest("Celebrate"), out _, out _))
                HeroOverlayTriggeredCount++;
        }

        int eventOffsetBefore = context.Events.Count<AnimationEvent>();
        _heroAnimator.Step(context, fixedDeltaTime);

        // Attach held relic prop onto RightHandSocket once graph sockets are registered on the visual entity.
        if (!_heroPropAttached && context.World.Exists(RuinsAdventureLevel.PlayerPropEntity) &&
            context.Animations.GetClipCount(heroVisual) > 0u &&
            context.Animations is IAnimationLayerView layerView &&
            layerView.TryGetSocketPose(heroVisual, RuinsAdventureLevel.HeroRightHandSocket, out _))
        {
            layerView.AttachEntityToSocket(heroVisual, RuinsAdventureLevel.HeroRightHandSocket, RuinsAdventureLevel.PlayerPropEntity);
            _heroPropAttached = true;
            HeroPropAttachCount++;
        }

        // Gameplay-layer animation event -> VFX dispatch (ADR 0349 D3: animation module has zero VFX dependency).
        ReadOnlySpan<AnimationEvent> animEvents = context.Events.Read<AnimationEvent>();
        for (int i = eventOffsetBefore; i < animEvents.Length; ++i)
        {
            ref readonly AnimationEvent ev = ref animEvents[i];
            if (ev.Entity != heroVisual || ev.EventId != RuinsAdventureLevel.FootstepEventId) continue;
            FootstepEventCount++;
            TotalFootstepEventCount++;
            _footstepEventLog.Add((tick, ev.Payload));
            if (_vfxPackage is not null)
            {
                float burstScale = ev.Payload == 3 ? 1.35f : 1.0f;
                uint seed = unchecked(1001u + (uint)tick * 31u + (uint)ev.Payload);
                if (_vfxPackage.PlayOneShot(RuinsAdventureLevel.VfxFootstepDustId, _controller.Position, Vector3.UnitY, burstScale, seed).IsValid)
                {
                    FootstepVfxTriggeredCount++;
                    TotalFootstepVfxTriggeredCount++;
                    VfxBurstTriggerCount++;
                }
            }
        }

        context.Animations.Step(fixedDeltaTime);
        LastAnimationStats = context.Animations.GetStats();
        if (context.Animations.GetClipCount(heroVisual) > 0u && _heroAnimator.TryGetState(heroVisual, out AnimatorSnapshot snap))
        {
            string stateName = _heroAnimBinding.Graph.States[snap.StateIndex].Name;
            ActiveHeroAnimationState = stateName;
            if (_heroVisitedStates.Count == 0 || !string.Equals(_heroVisitedStates[^1], stateName, StringComparison.Ordinal))
                _heroVisitedStates.Add(stateName);
        }
        if (_guardianAnimBinding is not null &&
            context.Animations.GetClipCount(_guardianAnimBinding.EntityGuid) > 0u &&
            _heroAnimator.TryGetState(_guardianAnimBinding.EntityGuid, out AnimatorSnapshot gSnap))
        {
            ActiveGuardianAnimationState = _guardianAnimBinding.Graph.States[gSnap.StateIndex].Name;
        }
    }

    private void DrawGameplayHud(IGameContext context)
    {
        int clamped = Math.Clamp(CrystalsCollected, 0, RuinsAdventureLevel.TotalCrystals);
        string cpLabel = CheckpointId == "checkpoint_b" ? "CP: PLAZA" : "CP: START";
        string status = _lockedExitHint ? "EXIT LOCKED (NEED 10)" : cpLabel;
        if (_activeUi is not null)
        {
            context.Hud.Clear();
            _uiData.SetString(_pCrystalsLabel, CrystalHudLabels[clamped]);
            _uiData.SetFloat(_pProgress, clamped / (double)RuinsAdventureLevel.TotalCrystals);
            _uiData.SetString(_pStatusLabel, status);
            _activeUi.AttachViewport(Math.Max(1u, context.Ui.ViewportWidth), Math.Max(1u, context.Ui.ViewportHeight), context.Ui.SafeArea);
            context.Ui.Submit(_activeUi.BuildBatches());
            return;
        }

        context.Hud.Clear();
        context.Hud.DrawRect(18.0f, 18.0f, 320.0f, 88.0f, HudColor.PanelDark);
        context.Hud.DrawOutline(18.0f, 18.0f, 320.0f, 88.0f, 2.0f, HudColor.AccentCyan);
        context.Hud.DrawText(32.0f, 28.0f, CrystalHudLabels[clamped], HudColor.White, 2.0f);
        context.Hud.DrawProgressBar(32.0f, 52.0f, 292.0f, 16.0f, clamped / (float)RuinsAdventureLevel.TotalCrystals,
            HudColor.Black, HudColor.AccentGold, HudColor.MutedGray);
        context.Hud.DrawText(32.0f, 76.0f, status, _lockedExitHint ? HudColor.AccentGold : HudColor.MutedGray, 2.0f);
    }

    private sealed class EmptyInputState : IInputState
    {
        public bool IsKeyDown(KeyCode key) => false;
        public bool WasKeyPressed(KeyCode key) => false;
        public bool WasKeyReleased(KeyCode key) => false;
        public Vector2 PointerPosition => new(-1.0f, -1.0f);
        public Vector2 PointerDelta => Vector2.Zero;
        public Vector2 WheelDelta => Vector2.Zero;
        public bool IsPointerDown(PointerButton button) => false;
        public bool IsWindowFocused => true;
    }
}
