using Dalamud.Game.ClientState.Objects.Enums;
using Glamourer.Api.Enums;
using Glamourer.Interop.Penumbra;
using Luna;
using Penumbra.Api.Enums;
using Penumbra.GameData.Actors;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Interop;
using Penumbra.GameData.Structs;
using ModelType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase.ModelType;

namespace Glamourer.MountReplacement;

public sealed unsafe class MountModelOverrides(MountReplacementManager manager, ActorManager actors,
    ActorObjectManager objects, PenumbraSubscriber penumbra) : IService
{
    private readonly Lock _lock = new();
    private readonly Dictionary<ushort, RemoteOverride> _remote = [];
    private readonly Dictionary<ushort, ScaledMount> _scales = [];
    private (MountInstance Mount, MountModelState State)? _local;

    internal event Action<nint>? LocalStateChanged;

    internal bool TryGetLocalState(Actor actor, out MountModelState state)
    {
        state = default;
        lock (_lock)
        {
            if (_local is not { } applied || applied.Mount.Address != actor.Address
             || !TryGetInstance(actor, out var mount, out _, out _) || applied.Mount != mount)
                return false;

            state = applied.State;
            return true;
        }
    }

    internal bool ApplyLocalOnCreation(Actor actor, nint modelId, nint equipData, MountInfo? target)
    {
        if (!TryGetInstance(actor, out var mount, out var identifier, out var rider, allowGPose: true)
         || !manager.IsLocalPlayerMount(identifier))
            return false;

        (MountInstance Mount, MountModelState State)? applied = null;
        var accepted = target == null;
        MountInfo? source = null;
        if (target != null && manager.Mounts.TryGetValue(mount.SourceMountId, out source))
        {
            accepted = TrySetModelId(modelId, source.ModelChara, target.ModelChara);
            if (accepted)
            {
                ApplyEquipment(equipData, target);
                applied = (mount, new MountModelState(source.Id, target.Id, target.ModelChara));
            }
        }

        lock (_lock)
        {
            if (accepted && source != null && target != null)
                ApplyScale(actor, mount, rider, source, target);
            else
                RestoreScale(actor, mount);

            if (actor.IsGPoseOrCutscene || _local == applied)
                return accepted;

            _local = applied;
        }

        LocalStateChanged?.Invoke(actor.Address);
        return accepted;
    }

    internal bool IsRemoteMount(Actor actor)
        => TryGetInstance(actor, out _, out var identifier, out _) && !manager.IsLocalPlayerMount(identifier);

    internal GlamourerApiEc ApplyRemote(Actor actor, MountModelState state, uint key)
    {
        if (!TryGetInstance(actor, out var mount, out var identifier, out _) || manager.IsLocalPlayerMount(identifier))
            return GlamourerApiEc.InvalidState;

        // Lightless can deliver an update for the previous mount after the other player has changed mounts.
        if (mount.SourceMountId != state.SourceMountId)
            return GlamourerApiEc.Success;

        if (!state.TryResolve(manager.Mounts, out var source, out var target))
            return GlamourerApiEc.InvalidState;

        if (!penumbra.Available)
            return GlamourerApiEc.UnknownError;

        if (source.Id == target.Id)
        {
            ClearRemote(actor, key);
            return GlamourerApiEc.Success;
        }

        var next = new RemoteOverride(mount, source, target, key);
        lock (_lock)
        {
            if (_remote.TryGetValue(mount.Index, out var previous) && previous.Mount == mount)
            {
                if (previous.Key != key)
                    return GlamourerApiEc.InvalidKey;
                if (previous == next)
                    return GlamourerApiEc.Success;
            }

            _remote[mount.Index] = next;
        }

        RedrawMount(identifier, mount.Index);
        return GlamourerApiEc.Success;
    }

    internal bool ClearRemote(Actor actor, uint key)
    {
        if (!TryGetInstance(actor, out var mount, out var identifier, out _))
            return false;

        lock (_lock)
        {
            if (!_remote.TryGetValue(mount.Index, out var applied) || applied.Mount != mount || applied.Key != key)
                return false;

            _remote.Remove(mount.Index);
            RestoreScale(actor, mount);
        }

        RedrawMount(identifier, mount.Index);
        return true;
    }

    internal void ApplyRemoteOnCreation(Actor actor, nint modelId, nint equipData)
    {
        lock (_lock)
        {
            if (_remote.Count == 0
             || !TryGetInstance(actor, out var mount, out _, out var rider, allowGPose: true)
             || !TryFindRemote(actor, mount, out var applied))
                return;

            if (TrySetModelId(modelId, applied.Source.ModelChara, applied.Target.ModelChara))
            {
                ApplyEquipment(equipData, applied.Target);
                ApplyScale(actor, mount, rider, applied.Source, applied.Target);
            }
            else
            {
                RestoreScale(actor, mount);
            }
        }
    }

    internal void Prune()
    {
        lock (_lock)
        {
            foreach (var (index, applied) in _remote)
            {
                if (!TryGetInstance(objects.Objects[index], out var mount, out _, out _) || applied.Mount != mount)
                    _remote.Remove(index);
            }

            if (_local is { } local
             && (!TryGetInstance(objects.Objects[local.Mount.Index], out var localMount, out _, out _) || localMount != local.Mount))
                _local = null;

            foreach (var (index, scaled) in _scales)
            {
                var actor = objects.Objects[index];
                if (!TryGetInstance(actor, out var mount, out _, out var rider, allowGPose: true) || scaled.Mount != mount)
                    _scales.Remove(index);
                else
                    scaled.Apply(actor, rider);
            }
        }
    }

    internal void RestoreAll()
    {
        RemoteOverride[] active;
        lock (_lock)
        {
            active = _remote.Values.ToArray();
            _remote.Clear();
            _local = null;

            foreach (var (index, scaled) in _scales)
            {
                var actor = objects.Objects[index];
                if (TryGetInstance(actor, out var mount, out _, out _, allowGPose: true) && mount == scaled.Mount)
                    scaled.Scale.Restore(ref actor.AsObject->Scale);
            }

            _scales.Clear();
        }

        foreach (var applied in active)
        {
            if (TryGetInstance(objects.Objects[applied.Mount.Index], out var mount, out var identifier, out _) && mount == applied.Mount)
                RedrawMount(identifier, mount.Index);
        }
    }

    private void ApplyScale(Actor actor, MountInstance mount, Actor rider, MountInfo source, MountInfo target)
    {
        if (!_scales.TryGetValue(mount.Index, out var scaled) || scaled.Mount != mount)
            _scales[mount.Index] = scaled = new ScaledMount(mount, source, target);
        else
            scaled.Target = target;

        scaled.Apply(actor, rider);
    }

    private void RestoreScale(Actor actor, MountInstance mount)
    {
        if (_scales.Remove(mount.Index, out var scaled) && scaled.Mount == mount)
            scaled.Scale.Restore(ref actor.AsObject->Scale);
    }

    private bool TryGetInstance(Actor actor, out MountInstance mount, out ActorIdentifier identifier, out Actor rider,
        bool allowGPose = false)
    {
        mount = default;
        identifier = ActorIdentifier.Invalid;
        rider = Actor.Null;
        if (!actor.IsCharacter || (actor.IsGPoseOrCutscene && (!allowGPose || !objects.IsInGPose)))
            return false;

        identifier = actors.FromObject(actor, out rider, allowPlayerNpc: true, check: true, withoutIndex: false);
        if (identifier.Type != IdentifierType.Owned || identifier.Kind != ObjectKind.Mount)
            return false;

        if (actor.IsGPoseOrCutscene)
        {
            var gPoseRider = objects.Objects[actor.Index.Index - 1];
            if (gPoseRider.IsCharacter)
                rider = gPoseRider;
        }

        mount = new MountInstance(actor.Index.Index, actor.Address, actor.AsObject->GetGameObjectId().ObjectId,
            identifier.DataId.Id, identifier.HomeWorld.Id, identifier.PlayerName.ToString());
        return true;
    }

    private bool TryFindRemote(Actor actor, in MountInstance mount, out RemoteOverride applied)
    {
        if (!actor.IsGPoseOrCutscene)
            return _remote.TryGetValue(actor.Index.Index, out applied) && applied.Mount == mount;

        foreach (var candidate in _remote.Values)
        {
            if (candidate.Mount.SameIdentity(mount))
            {
                applied = candidate;
                return true;
            }
        }

        applied = default;
        return false;
    }

    private void RedrawMount(in ActorIdentifier identifier, ushort fallbackIndex)
    {
        if (!objects.IsInGPose)
        {
            penumbra.Redraw(fallbackIndex);
            return;
        }

        if (objects.TryGetValue(identifier, out var data) && data.Objects.Count > 0)
        {
            foreach (var obj in data.Objects)
                penumbra.Redraw(obj.Index.Index, obj.IsGPoseOrCutscene ? RedrawType.Redraw : RedrawType.AfterGPose);
            return;
        }

        penumbra.Redraw(fallbackIndex, RedrawType.AfterGPose);
    }

    private static void ApplyEquipment(nint equipData, MountInfo target)
    {
        if (equipData == nint.Zero || (ModelType)target.ModelType != ModelType.DemiHuman)
            return;

        var equip = (CharacterArmor*)equipData;
        equip[(int)HumanSlot.Head] = target.Head;
        equip[(int)HumanSlot.Body] = target.Body;
        equip[(int)HumanSlot.Legs] = target.Legs;
        equip[(int)HumanSlot.Feet] = target.Feet;
    }

    private static bool TrySetModelId(nint address, uint source, uint target)
    {
        if (address == nint.Zero)
            return false;

        var current = (uint*)address;
        if (*current == target)
            return true;
        if (*current != source)
            return false;

        *current = target;
        return true;
    }

    private readonly record struct MountInstance(ushort Index, nint Address, ulong ObjectId, uint SourceMountId, ushort World, string Owner)
    {
        public bool SameIdentity(in MountInstance other)
            => SourceMountId == other.SourceMountId && World == other.World && Owner == other.Owner;
    }
    private readonly record struct RemoteOverride(MountInstance Mount, MountInfo Source, MountInfo Target, uint Key);

    private sealed class ScaledMount(MountInstance mount, MountInfo source, MountInfo target)
    {
        public readonly MountInstance Mount = mount;
        public MountInfo Target = target;
        public MountScale Scale;

        public void Apply(Actor actor, Actor rider)
        {
            if (!MountReplacementApplier.TryGetRiderSkeleton(rider, out var skeleton))
                return;

            var index = skeleton / 100 - 1;
            if ((uint)index >= (uint)source.RaceScales.Length || index >= Target.RaceScales.Length)
                return;

            Scale.Apply(ref actor.AsObject->Scale, source.RaceScales[index], Target.RaceScales[index]);
        }
    }
}
