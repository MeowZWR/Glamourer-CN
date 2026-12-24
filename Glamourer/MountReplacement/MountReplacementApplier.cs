using Dalamud.Hooking;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Glamourer.Interop;
using Glamourer.Interop.Penumbra;
using Luna;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;
using Penumbra.Api.Wrappers;
using Penumbra.GameData.Actors;
using Penumbra.GameData.Interop;

namespace Glamourer.MountReplacement;

public sealed unsafe class MountReplacementApplier : IRequiredService, IDisposable
{
    private const int    TemporaryModPriority = 99;
    private const string TemporaryModTag      = "GlamourerMountReplacement";
    private const string BoardSoundTag        = "GlamourerMountBoardSounds";
    private const string BasePap              = "mount.pap";

    private const string SetRideBgmSig =
        "48 8B 05 ?? ?? ?? ?? 48 85 C0 74 ?? 83 78 08 06 76 ?? 48 8B 80 C0 00 00 00 66 89 88 4C 02 00 00";

    private static readonly string[] RiderPapNames =
    [
        BasePap, "mount01.pap", "mount02.pap", "mount03.pap", "mount04.pap", "mount05.pap", "mount06.pap", "mount07.pap", "mount08.pap",
    ];

    private static readonly HashSet<string> NoPaps = [];

    private readonly MountReplacementManager _manager;
    private readonly MountModelOverrides      _models;
    private readonly PenumbraSubscriber      _penumbra;
    private readonly ActorManager            _actors;
    private readonly ActorObjectManager      _objects;
    private readonly IDataManager       _gameData;
    private readonly IClientState       _clientState;
    private readonly IFramework         _framework;
    private readonly HookManager        _hooks;
    private readonly AddTemporaryMod    _addTemporaryMod;
    private readonly RemoveTemporaryMod _removeTemporaryMod;
    private readonly ResolvePath        _resolvePath;
    private readonly EventSubscriber    _penumbraInitialized;
    private readonly EventSubscriber<ModSettingChange, Guid, string, bool> _modSettingChanged;
    private readonly Task<Hook<SetRideBgm>> _rideBgmHook;

    private readonly Dictionary<(byte Type, ushort Model), HashSet<string>> _riderPaps = [];
    private readonly HashSet<Guid> _installedCollections = [];
    private readonly Dictionary<Guid, Dictionary<string, string>> _installedSwaps = [];
    private readonly Dictionary<string, string> _boardSounds = new(StringComparer.OrdinalIgnoreCase);
    private readonly PapLoadTable? _papLoadTable;
    private Guid _boardCollection;
    private bool _boardSoundsInstalled;

    private (uint Source, uint Target, Guid Collection, ushort Skeleton) _request;
    private uint _appliedTarget;
    private bool _modSwapsDirty;
    private bool _boardSoundsDirty;

    internal string? ActiveStatus { get; private set; }

    private delegate nint SetRideBgm(ushort bgmId);

    public MountReplacementApplier(MountReplacementManager manager, MountModelOverrides models, PenumbraSubscriber penumbra,
        ActorManager actors, ActorObjectManager objects, IDataManager gameData, IClientState clientState, IFramework framework, HookManager hooks,
        IDalamudPluginInterface pluginInterface)
    {
        _manager     = manager;
        _models      = models;
        _penumbra    = penumbra;
        _actors      = actors;
        _objects     = objects;
        _gameData    = gameData;
        _clientState = clientState;
        _framework   = framework;
        _hooks       = hooks;
        _rideBgmHook = OptionalHooks.Signature<SetRideBgm>(_hooks, "MountReplacementRideBgm", SetRideBgmSig, SetRideBgmDetour);
        _papLoadTable        = PapLoadTable.Read(gameData.GetFile("chara/xls/animation/papLoadTable.plt")?.Data);
        _addTemporaryMod     = new AddTemporaryMod(pluginInterface);
        _removeTemporaryMod  = new RemoveTemporaryMod(pluginInterface);
        _resolvePath         = new ResolvePath(pluginInterface);
        _penumbraInitialized = Initialized.Subscriber(pluginInterface, OnPenumbraInitialized);
        _modSettingChanged   = ModSettingChanged.Subscriber(pluginInterface, OnModSettingChanged);
        _penumbra.GameState.CreatingCharacterBase += OnCreatingCharacterBase;
        _penumbra.Collections.CollectionChanged   += OnCollectionChanged;
        _manager.Changed                          += OnChanged;
        _clientState.Login                        += OnPenumbraInitialized;
        _framework.Update                         += OnFramework;
        _modSwapsDirty    = true;
        _boardSoundsDirty = true;
    }

    public void Dispose()
    {
        _penumbra.GameState.CreatingCharacterBase -= OnCreatingCharacterBase;
        _penumbra.Collections.CollectionChanged   -= OnCollectionChanged;
        _manager.Changed                          -= OnChanged;
        _clientState.Login                        -= OnPenumbraInitialized;
        _framework.Update                         -= OnFramework;
        _hooks.DisposeHook("MountReplacementRideBgm");
        _penumbraInitialized.Dispose();
        _modSettingChanged.Dispose();
        ClearSwaps();
        ClearBoardSounds();
        _models.RestoreAll();
        if (_appliedTarget != 0 && TryGetCurrentMount(out var mount, out var identifier, out _))
            RedrawMount(identifier, mount);
    }

    private void OnCreatingCharacterBase(in CreatingCharacterBaseArguments args)
    {
        Actor actor = args.GameObject;
        if (actor.IsGPoseOrCutscene && !_objects.IsInGPose)
            return;

        var identifier = actor.GetIdentifier(_actors);
        if (!_manager.IsLocalPlayerMount(identifier))
        {
            _models.ApplyRemoteOnCreation(actor, args.ModelId, args.EquipData);
            return;
        }

        // Penumbra has selected the collection and has yet to request the draw object's resources.
        UpdateReplacement(identifier.DataId.Id, args.CollectionId);
        var target = _manager.Mounts.GetValueOrDefault(_appliedTarget);
        if (!_models.ApplyLocalOnCreation(actor, args.ModelId, args.EquipData, target) && target != null)
            ActiveStatus = $"无法应用 {target.Name} 的模型 ID。游戏创建坐骑时传入了意外的模型 ID。";
    }

    private nint SetRideBgmDetour(ushort bgmId)
    {
        if (_manager.Enabled)
        {
            var player = _objects.Player;
            if (player.IsCharacter)
            {
                var mountId = (uint)player.AsCharacter->Mount.MountId;
                if (mountId != 0
                 && _manager.Mounts.TryGetValue(mountId, out var source)
                 && bgmId == source.RideBgmId
                 && mountId == _request.Source
                 && _manager.Mounts.TryGetValue(_appliedTarget, out var target)
                 && target.RideBgmId != 0
                 && target.RideBgmId != bgmId)
                    bgmId = target.RideBgmId;
            }
        }

        return _rideBgmHook.Result.Original(bgmId);
    }

    private void OnChanged()
    {
        _boardSoundsDirty = true;
        RefreshCurrentMount(force: false);
    }

    private void OnPenumbraInitialized()
        => _modSwapsDirty = true;

    private void OnModSettingChanged(ModSettingChange type, Guid collectionId, string modDirectory, bool inherited)
    {
        if (type is not (ModSettingChange.TemporaryMod or ModSettingChange.TemporarySetting)
         && (collectionId == Guid.Empty || collectionId == _request.Collection || collectionId == _boardCollection
          || _installedCollections.Contains(collectionId)))
            _modSwapsDirty = true;
    }

    private void OnCollectionChanged(in CollectionChangedArguments args)
    {
        if ((byte)args.Type is not ((byte)ApiCollectionType.Current or ApiCollectionTypeExtensions.Inactive or ApiCollectionTypeExtensions.Temporary))
            _modSwapsDirty = true;
    }

    private void OnFramework(IFramework framework)
    {
        _models.Prune();
        var refresh = _modSwapsDirty;
        _modSwapsDirty = false;
        UpdateBoardSounds(refresh);

        if (!_manager.Enabled && _request.Source == 0 && !refresh)
            return;

        if (!TryGetCurrentMount(out _, out _, out var mountId))
        {
            if (_request.Source != 0 || (refresh && _installedCollections.Count > 0))
                UpdateReplacement(0, Guid.Empty, force: refresh);
            return;
        }

        TryGetPlayerSkeleton(out var skeleton);
        if (refresh || mountId != _request.Source || skeleton != _request.Skeleton)
            RefreshCurrentMount(force: refresh);
    }

    private void RefreshCurrentMount(bool force)
    {
        if (!TryGetCurrentMount(out var mount, out var identifier, out var mountId))
        {
            UpdateReplacement(0, Guid.Empty);
            return;
        }

        try
        {
            var collection = _manager.Enabled && _penumbra.Available
                ? _penumbra.Collections.ObjectCollectionId(mount.Index.Index).Identifier
                : Guid.Empty;
            TryGetPlayerSkeleton(out var skeleton);
            var configuredTarget = mountId != 0 && _manager.TryGetTarget(mountId, out var match) ? match.Id : 0;
            var stateChanged = _request != (mountId, configuredTarget, collection, skeleton);
            if (!UpdateReplacement(mountId, collection, force))
                return;

            if (!stateChanged)
                return;

            RedrawMount(identifier, mount);
            RedrawLocalPlayer();
        }
        catch (Exception e)
        {
            Glamourer.Log.Warning($"[MountReplacement] Could not refresh the current mount: {e.Message}");
        }
    }

    private bool TryGetCurrentMount(out Actor mount, out ActorIdentifier identifier, out uint mountId)
    {
        if (TryGetMountActor(_objects.Objects[1], out mount, out identifier, out mountId))
            return true;

        if (_objects.IsInGPose && _objects.GPosePlayer.Valid
         && TryGetMountActor(_objects.Objects[_objects.GPosePlayer.Index.Index + 1], out mount, out identifier, out mountId))
            return true;

        mount      = Actor.Null;
        identifier = ActorIdentifier.Invalid;
        mountId    = 0;
        return false;
    }

    private bool TryGetMountActor(Actor candidate, out Actor mount, out ActorIdentifier identifier, out uint mountId)
    {
        mount      = candidate;
        identifier = ActorIdentifier.Invalid;
        mountId    = 0;
        if (!mount.Valid)
            return false;

        identifier = mount.GetIdentifier(_actors);
        if (!_manager.IsLocalPlayerMount(identifier))
            return false;

        mountId = identifier.DataId.Id;
        return true;
    }

    private void RedrawMount(in ActorIdentifier identifier, Actor fallback)
    {
        if (!_objects.IsInGPose)
        {
            _penumbra.Redraw(fallback.Index.Index);
            return;
        }

        if (_objects.TryGetValue(identifier, out var data) && data.Objects.Count > 0)
        {
            foreach (var actor in data.Objects)
                _penumbra.Redraw(actor.Index.Index, actor.IsGPoseOrCutscene ? RedrawType.Redraw : RedrawType.AfterGPose);
            return;
        }

        _penumbra.Redraw(fallback.Index.Index, fallback.IsGPoseOrCutscene ? RedrawType.Redraw : RedrawType.AfterGPose);
    }

    private void RedrawLocalPlayer()
    {
        var player = _objects.Player;
        if (!_objects.IsInGPose)
        {
            if (player.Valid)
                _penumbra.Redraw(player.Index.Index);
            return;
        }

        var gPosePlayer = _objects.GPosePlayer;
        if (gPosePlayer.Valid)
            _penumbra.Redraw(gPosePlayer.Index.Index, RedrawType.Redraw);
        if (player.Valid)
            _penumbra.Redraw(player.Index.Index, RedrawType.AfterGPose);
    }

    private bool UpdateReplacement(uint mountId, Guid mountCollection, bool force = false)
    {
        var target = mountId != 0 && _manager.TryGetTarget(mountId, out var match) ? match : null;

        TryGetPlayerSkeleton(out var skeleton);
        var request = (mountId, target?.Id ?? 0, mountCollection, skeleton);
        if (!force && _request == request)
            return false;

        var playerPaths      = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sounds           = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var playerCollection = Guid.Empty;
        var preBuilt         = false;
        if (_request == request)
        {
            if (target == null || !_penumbra.Available || !_manager.Mounts.TryGetValue(mountId, out var currentSource)
             || MountModelState.CompatibilityIssue(currentSource, target) != null)
            {
                if (_installedCollections.Count == 0)
                    return false;
            }
            else
            {
                playerCollection = _penumbra.Collections.PlayerCollectionId.Identifier;
                if (playerCollection != Guid.Empty && mountCollection != Guid.Empty)
                {
                    preBuilt = TryBuildReplacementSwaps(mountCollection, playerCollection, currentSource, target, skeleton, playerPaths,
                        sounds);
                    if (preBuilt && InstalledUnchanged(mountCollection, sounds, playerCollection, playerPaths))
                        return false;
                }
            }
        }

        _request = request;
        var hadReplacement = _appliedTarget != 0;
        _appliedTarget = 0;
        ActiveStatus = null;
        ClearSwaps();
        if (target == null || !_manager.Mounts.TryGetValue(mountId, out var source))
            return hadReplacement;

        if (MountModelState.CompatibilityIssue(source, target) is { } issue)
        {
            ActiveStatus = $"{source.Name} → {target.Name}：{issue}";
            return hadReplacement;
        }

        if (!_penumbra.Available)
        {
            ActiveStatus = "Penumbra 当前不可用，无法重绘坐骑。";
            return hadReplacement;
        }

        _appliedTarget = target.Id;
        ActiveStatus = $"模型 ID 同步（{source.Name} → {target.Name}）";
        if (_installedCollections.Count > 0)
        {
            ActiveStatus += "。Penumbra 未能移除上一次的骑手姿势和音效映射。";
            return true;
        }

        try
        {
            if (playerCollection == Guid.Empty)
                playerCollection = _penumbra.Collections.PlayerCollectionId.Identifier;
            if (playerCollection == Guid.Empty || mountCollection == Guid.Empty)
            {
                ActiveStatus += "。无法取得骑手姿势和音效使用的 Penumbra 集合。";
                return true;
            }

            if (!preBuilt)
            {
                playerPaths.Clear();
                sounds.Clear();
                TryBuildReplacementSwaps(mountCollection, playerCollection, source, target, skeleton, playerPaths, sounds);
            }

            if ((mountCollection == playerCollection || InstallSwaps(mountCollection, sounds))
             && InstallSwaps(playerCollection, playerPaths))
                return true;
        }
        catch (Exception e)
        {
            Glamourer.Log.Warning($"[MountReplacement] Could not apply rider and sound swaps for {source.Id} → {target.Id}: {e.Message}");
        }

        ClearSwaps();
        ActiveStatus += "。Penumbra 未能注册骑手姿势和音效映射。";
        return true;
    }

    private bool TryBuildReplacementSwaps(Guid mountCollection, Guid playerCollection, MountInfo source, MountInfo target,
        ushort skeleton, Dictionary<string, string> playerPaths, Dictionary<string, string> sounds)
    {
        AddRiderAnimationSwaps(playerPaths, source, target, skeleton);
        AddSoundSwaps(sounds, source, target);
        var playerSounds = mountCollection == playerCollection
            ? null
            : new Dictionary<string, string>(sounds, StringComparer.OrdinalIgnoreCase);

        if (HasKeyConflict(playerCollection, playerPaths)
         || HasKeyConflict(mountCollection, sounds)
         || (playerSounds != null && HasKeyConflict(playerCollection, playerSounds)))
            return false;

        ResolveSwaps(playerCollection, playerPaths);
        ResolveSwaps(mountCollection, sounds);
        if (playerSounds == null)
        {
            foreach (var (path, destination) in sounds)
                playerPaths[path] = destination;
        }
        else
        {
            foreach (var (path, destination) in playerSounds)
            {
                var resolved = ResolvePathInCollection(playerCollection, destination);
                playerPaths[path] = resolved.Equals(destination, StringComparison.OrdinalIgnoreCase)
                    ? sounds[path]
                    : resolved;
            }
        }

        return true;
    }

    private static string FallbackPap(string name)
        => name == BasePap ? "mount01.pap" : BasePap;

    private void AddRiderAnimationSwaps(Dictionary<string, string> swaps, MountInfo source, MountInfo target, ushort skeleton)
    {
        if (_papLoadTable == null || skeleton == 0)
            return;

        var sourcePaps = RiderPaps(source);
        var targetPaps = RiderPaps(target);
        if (sourcePaps.Count == 0 || targetPaps.Count == 0)
            return;

        foreach (var name in RiderPapNames)
        {
            if (!sourcePaps.Contains(name))
                continue;

            var targetName = targetPaps.Contains(name) ? name
                : targetPaps.Contains(FallbackPap(name)) ? FallbackPap(name)
                : null;
            if (targetName == null)
                continue;

            var (sourceSkeleton, sourceDir) = _papLoadTable.Resolve(skeleton, AnimationDirectory(source), name);
            var sourcePath = PapPath(sourceSkeleton, sourceDir, name);
            if (!_gameData.FileExists(sourcePath))
                continue;

            var (targetSkeleton, targetDir) = _papLoadTable.Resolve(skeleton, AnimationDirectory(target), targetName);
            var dest = ExistingPap(targetSkeleton, targetDir, targetName);
            if (dest != null && dest != sourcePath)
                swaps[sourcePath] = dest;
        }
    }

    private string? ExistingPap(ushort skeleton, string directory, string name)
    {
        var path = PapPath(skeleton, directory, name);
        if (_gameData.FileExists(path))
            return path;

        path = PapPath(skeleton, directory, FallbackPap(name));
        return _gameData.FileExists(path) ? path : null;
    }

    private bool TryGetPlayerSkeleton(out ushort skeleton)
        => TryGetRiderSkeleton(_objects.IsInGPose && _objects.GPosePlayer.Valid ? _objects.GPosePlayer : _objects.Player, out skeleton);

    internal static bool TryGetRiderSkeleton(Actor rider, out ushort skeleton)
    {
        skeleton = 0;
        if (!rider.IsCharacter)
            return false;

        var model = rider.Model;
        var customize = model.IsHuman ? model.AsHuman->Customize : rider.AsCharacter->DrawData.CustomizeData;
        skeleton = SkeletonOf(customize.Race, customize.Tribe, customize.Sex);
        return true;
    }

    private static ushort SkeletonOf(byte race, byte tribe, byte sex)
    {
        var female = sex != 0;
        return race switch
        {
            1 => (ushort)(tribe == 2 ? (female ? 401 : 301) : (female ? 201 : 101)),
            2 => (ushort)(female ? 601 : 501),
            3 => (ushort)(female ? 1201 : 1101),
            4 => (ushort)(female ? 801 : 701),
            5 => (ushort)(female ? 1001 : 901),
            6 => (ushort)(female ? 1401 : 1301),
            7 => (ushort)(female ? 1601 : 1501),
            8 => (ushort)(female ? 1801 : 1701),
            _ => 101,
        };
    }

    private static string AnimationDirectory(MountInfo mount)
        => $"mt_{(mount.ModelType == 2 ? 'd' : 'm')}{mount.Model:D4}";

    private static string PapPath(ushort skeleton, string directory, string name)
        => $"chara/human/c{skeleton:D4}/animation/a0001/{directory}/resident/{name}";

    private void AddSoundSwaps(Dictionary<string, string> swaps, MountInfo source, MountInfo target)
    {
        if (source.SoundPack != 0 && target.SoundPack != 0 && source.SoundPack != target.SoundPack)
            AddSoundFile(swaps, $"sound/battle/mon/{source.SoundPack}.scd", $"sound/battle/mon/{target.SoundPack}.scd");
    }

    private void UpdateBoardSounds(bool refresh)
    {
        var collection = PlayerSoundCollection();
        if (!_boardSoundsDirty && !refresh && collection == _boardCollection)
            return;

        _boardSoundsDirty = false;
        if (collection == Guid.Empty)
        {
            ClearBoardSounds();
            return;
        }

        var swaps = BuildRawBoardSounds();
        if (collection == _boardCollection)
        {
            if (swaps.Count == 0 && !_boardSoundsInstalled)
                return;

            if (!HasKeyConflict(_boardSounds, swaps))
            {
                ResolveSwaps(collection, swaps);
                if (SameSwaps(_boardSounds, swaps))
                {
                    if (_boardSoundsInstalled || swaps.Count == 0)
                        return;

                    _boardSoundsInstalled = TryAddTemporary(BoardSoundTag, collection, swaps);
                    return;
                }

                ClearBoardSounds();
                InstallBoardSounds(collection, swaps);
                return;
            }
        }

        ClearBoardSounds();
        ResolveSwaps(collection, swaps);
        InstallBoardSounds(collection, swaps);
    }

    private void InstallBoardSounds(Guid collection, Dictionary<string, string> swaps)
    {
        _boardCollection = collection;
        _boardSounds.Clear();
        foreach (var (path, destination) in swaps)
            _boardSounds[path] = destination;

        if (swaps.Count > 0)
            _boardSoundsInstalled = TryAddTemporary(BoardSoundTag, collection, swaps);
    }

    private Dictionary<string, string> BuildRawBoardSounds()
    {
        var swaps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!_manager.Enabled || !_penumbra.Available)
            return swaps;

        foreach (var rule in _manager.Rules)
        {
            if (!rule.Enabled || rule.Source == 0 || rule.Target == 0)
                continue;
            if (!_manager.Mounts.TryGetValue(rule.Source, out var source)
             || !_manager.Mounts.TryGetValue(rule.Target, out var target))
                continue;

            AddBoardSound(swaps, source.SummonSound, target.SummonSound);
            AddBoardSound(swaps, source.DismissSound, target.DismissSound);
        }

        return swaps;
    }

    private Guid PlayerSoundCollection()
    {
        if (!_penumbra.Available)
            return Guid.Empty;

        var player = _objects.Player;
        if (player.Valid)
        {
            var id = _penumbra.Collections.ObjectCollectionId(player.Index.Index).Identifier;
            if (id != Guid.Empty)
                return id;
        }

        return _penumbra.Collections.PlayerCollectionId.Identifier;
    }

    private void ClearBoardSounds()
    {
        if (_boardSoundsInstalled && _boardCollection != Guid.Empty)
        {
            try
            {
                _removeTemporaryMod.Invoke(BoardSoundTag, _boardCollection, TemporaryModPriority);
            }
            catch (Exception e)
            {
                Glamourer.Log.Warning($"[MountReplacement] Failed to remove summon and dismiss sounds: {e.Message}");
            }
        }

        _boardCollection      = Guid.Empty;
        _boardSoundsInstalled = false;
        _boardSounds.Clear();
    }

    private static bool SameSwaps(Dictionary<string, string> left, Dictionary<string, string> right)
    {
        if (left.Count != right.Count)
            return false;

        foreach (var (path, destination) in left)
        {
            if (!right.TryGetValue(path, out var other) || !destination.Equals(other, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private bool HasKeyConflict(Guid collection, Dictionary<string, string> swaps)
        => _installedSwaps.TryGetValue(collection, out var installed) && HasKeyConflict(installed, swaps);

    private static bool HasKeyConflict(Dictionary<string, string> installed, Dictionary<string, string> swaps)
    {
        if (installed.Count == 0 || swaps.Count == 0)
            return false;

        foreach (var destination in swaps.Values)
        {
            if (installed.ContainsKey(destination))
                return true;
        }

        return false;
    }

    private void AddBoardSound(Dictionary<string, string> swaps, string source, string target)
    {
        if (source.Length == 0 || target.Length == 0 || source == target)
            return;

        AddSoundFile(swaps, $"sound/battle/etc/{source}.scd", $"sound/battle/etc/{target}.scd");
    }

    private void AddSoundFile(Dictionary<string, string> swaps, string from, string to)
    {
        if (from != to && _gameData.FileExists(from) && _gameData.FileExists(to))
            swaps[from] = to;
    }

    private HashSet<string> RiderPaps(MountInfo mount)
    {
        if (mount.ModelType is not (2 or 3))
            return NoPaps;

        var key = (mount.ModelType, mount.Model);
        if (_riderPaps.TryGetValue(key, out var cached))
            return cached;

        var directory = AnimationDirectory(mount);
        var names     = new HashSet<string>();
        for (var race = 1; race <= 18; ++race)
        {
            foreach (var name in RiderPapNames)
            {
                if (_gameData.FileExists(PapPath((ushort)(race * 100 + 1), directory, name)))
                    names.Add(name);
            }
        }

        return _riderPaps[key] = names;
    }

    private void ResolveSwaps(Guid collection, Dictionary<string, string> swaps)
    {
        foreach (var (path, destination) in swaps.ToArray())
            swaps[path] = ResolvePathInCollection(collection, destination);
    }

    private string ResolvePathInCollection(Guid collection, string path)
    {
        try
        {
            var result = _resolvePath.Invoke(collection, path, out var resolved);
            if (result != PenumbraApiEc.Success || string.IsNullOrEmpty(resolved))
                return path;

            var normalized = resolved.Replace('\\', '/');
            return path.Equals(normalized, StringComparison.OrdinalIgnoreCase) ? path : resolved;
        }
        catch (Exception e)
        {
            Glamourer.Log.Debug($"[MountReplacement] Failed to resolve {path}: {e.Message}");
            return path;
        }
    }

    private bool TryAddTemporary(string tag, Guid collection, Dictionary<string, string> swaps)
    {
        var result = _addTemporaryMod.Invoke(tag, collection, swaps, string.Empty, TemporaryModPriority);
        if (result == PenumbraApiEc.Success)
            return true;

        Glamourer.Log.Warning($"[MountReplacement] Failed to register mount resources: {result}.");
        return false;
    }

    private bool InstallSwaps(Guid collection, Dictionary<string, string> swaps)
    {
        if (swaps.Count == 0)
            return true;

        if (!TryAddTemporary(TemporaryModTag, collection, swaps))
            return false;

        _installedCollections.Add(collection);
        _installedSwaps[collection] = swaps;
        Glamourer.Log.Debug($"[MountReplacement] Registered {swaps.Count} rider and sound swaps for {collection}.");
        return true;
    }

    private bool InstalledUnchanged(Guid mountCollection, Dictionary<string, string> sounds, Guid playerCollection,
        Dictionary<string, string> playerPaths)
    {
        var expected = 0;
        if (playerPaths.Count != 0)
        {
            if (!InstalledEquals(playerCollection, playerPaths))
                return false;

            ++expected;
        }

        if (mountCollection != playerCollection && sounds.Count != 0)
        {
            if (!InstalledEquals(mountCollection, sounds))
                return false;

            ++expected;
        }

        return _installedSwaps.Count == expected;
    }

    private bool InstalledEquals(Guid collection, Dictionary<string, string> swaps)
        => _installedSwaps.TryGetValue(collection, out var installed) && SameSwaps(installed, swaps);

    private void ClearSwaps()
    {
        foreach (var collection in _installedCollections.ToArray())
        {
            try
            {
                var result = _removeTemporaryMod.Invoke(TemporaryModTag, collection, TemporaryModPriority);
                if (result is PenumbraApiEc.Success or PenumbraApiEc.NothingChanged or PenumbraApiEc.CollectionMissing)
                {
                    _installedCollections.Remove(collection);
                    _installedSwaps.Remove(collection);
                }
                else
                    Glamourer.Log.Warning($"[MountReplacement] Failed to remove mount resources: {result}.");
            }
            catch (Exception e)
            {
                Glamourer.Log.Warning($"[MountReplacement] Failed to remove mount resources: {e.Message}");
            }
        }
    }
}
