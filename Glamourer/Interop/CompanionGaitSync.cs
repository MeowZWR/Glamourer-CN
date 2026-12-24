using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Luna;
using Penumbra.GameData.DataContainers;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Interop;
using BattleChara = FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using Companion = FFXIVClientStructs.FFXIV.Client.Game.Character.Companion;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Glamourer.Interop;

public sealed unsafe class CompanionGaitSync : IDisposable, IRequiredService
{
    private const ushort Idle   = 3;
    private const ushort Walk   = 13;
    private const ushort Run    = 22;
    private const ushort Sprint = 30;

    private const uint  SprintStatusId       = 50;
    private const uint  PelotonStatusId      = 1199;
    private const float MovedDistanceSquared = 0.0001f;
    private const byte  SkipBaseUpdate       = 0x20;

    private const string HookName = "CompanionGait.UpdateBaseAnimation";
    private const string UpdateBaseSig =
        "40 53 56 41 54 41 57 48 83 EC 48 48 8B 41 08 48 8B D9";

    private readonly HumanModelList                 _humans;
    private readonly IClientState                   _clientState;
    private readonly HookManager                    _hooks;
    private readonly Task<Hook<UpdateBaseDelegate>> _updateBaseHook;
    private readonly Sample[]                       _samples = new Sample[(int)ScreenActor.CutsceneStart];

    private int _depth;

    private delegate void UpdateBaseDelegate(TimelineContainer* timeline);

    public CompanionGaitSync(HumanModelList humans, IClientState clientState, HookManager hooks)
    {
        _humans         = humans;
        _clientState    = clientState;
        _hooks          = hooks;
        _updateBaseHook = OptionalHooks.Signature<UpdateBaseDelegate>(_hooks, HookName, UpdateBaseSig, UpdateBaseDetour);
    }

    public void Dispose()
        => _hooks.DisposeHook(HookName);

    private void UpdateBaseDetour(TimelineContainer* timeline)
    {
        if (timeline == null || _depth != 0)
        {
            _updateBaseHook.Result.Original(timeline);
            return;
        }

        var character = (Character*)timeline->OwnerObject;
        var player    = LocalPlayer();
        var follower  = IsHumanFollower(character, player);
        var desired   = follower && Moved(character) ? DesiredTimeline(player) : (ushort)0;
        var flags     = (byte*)timeline + 0x34E;
        var oldFlags  = *flags;
        if (desired != 0)
        {
            *flags                 = (byte)(oldFlags & ~SkipBaseUpdate);
            timeline->BaseOverride = desired;
        }
        else if (follower && GaitOf(timeline->BaseOverride) is not Gait.None)
        {
            timeline->BaseOverride = 0;
        }

        _depth++;
        _updateBaseHook.Result.Original(timeline);
        _depth--;

        if (desired != 0)
            *flags = oldFlags;
        if (!follower)
            return;

        var sequencer = &timeline->TimelineSequencer;
        var slot      = sequencer->GetSlotTimeline(0);
        if (desired != 0)
        {
            if (slot != desired && CanReplace(slot))
                sequencer->PlayTimeline(desired);
        }
        else if (GaitOf(slot) is not Gait.None)
        {
            sequencer->PlayTimeline(Idle);
        }
    }

    private bool Moved(Character* character)
    {
        var index = ((Actor)(GameObject*)character).Index.Index;
        if ((uint)index >= (uint)_samples.Length)
            return false;

        ref var sample = ref _samples[index];
        var position   = character->Position;
        var dx         = position.X - sample.X;
        var dz         = position.Z - sample.Z;
        var moved      = sample.Valid && dx * dx + dz * dz > MovedDistanceSquared;
        sample.X       = position.X;
        sample.Z       = position.Z;
        sample.Valid   = true;
        return moved;
    }

    private bool IsHumanFollower(Character* character, BattleChara* player)
    {
        if (_clientState.IsGPosing || character == null || player == null || character == player)
            return false;

        if (character->Mode is CharacterModes.Dead or CharacterModes.EmoteLoop or CharacterModes.InPositionLoop
            or CharacterModes.Performance)
            return false;

        var actor = (Actor)(GameObject*)character;
        if (actor.Index.Index >= (int)ScreenActor.CutsceneStart || !UsesHumanModel(character, actor))
            return false;

        if (character->ObjectKind is not ObjectKind.Companion)
            return false;

        var companion = (Companion*)character;
        return companion->Owner == (GameObject*)player || companion->OwnerId == player->EntityId;
    }

    private bool UsesHumanModel(Character* character, Actor actor)
    {
        var modelId = character->ModelContainer.ModelCharaId;
        return modelId == 0 || actor.Model.IsHuman || (modelId > 0 && _humans.IsHuman((uint)modelId));
    }

    private static ushort DesiredTimeline(BattleChara* player)
    {
        var shown = GaitOf(player->Timeline.TimelineSequencer.GetSlotTimeline(0));
        if (shown is Gait.None)
            shown = GaitOf(*(ushort*)((byte*)&player->Timeline + 0x2D8));

        if (player->HasStatus(SprintStatusId) || player->HasStatus(PelotonStatusId) || shown is Gait.Sprint)
            return Sprint;

        var control = Control.Instance();
        if (shown is Gait.Walk || (control != null && (control->IsWalking || control->IsWalkingDuringAutorun)))
            return Walk;

        return Run;
    }

    private static bool CanReplace(ushort timelineId)
        => timelineId is 0 or Idle or 198 or 212 or 213 || GaitOf(timelineId) is not Gait.None;

    private static Gait GaitOf(uint timelineId)
    {
        var id = (ushort)timelineId;
        if (id is >= 13 and <= 19 or >= 41 and <= 47)
            return Gait.Walk;
        if (id is >= 22 and <= 27 or >= 50 and <= 55)
            return Gait.Run;
        if (id is Sprint or 58)
            return Gait.Sprint;

        return Gait.None;
    }

    private static BattleChara* LocalPlayer()
    {
        var control = Control.Instance();
        return control == null ? null : control->LocalPlayer;
    }

    private struct Sample
    {
        public float X;
        public float Z;
        public bool  Valid;
    }

    private enum Gait : byte
    {
        None,
        Walk,
        Run,
        Sprint,
    }
}
