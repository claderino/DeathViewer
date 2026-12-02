using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Hooking;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Common.Math;
using Action = Lumina.Excel.Sheets.Action;
using Status = Lumina.Excel.Sheets.Status;

namespace DeathViewer.Game;

/// <summary>
/// Hooks the same game packet handlers DeathRecap uses (ActionEffect + ActorControl)
/// so we trigger exactly when DeathRecap reports a death, and keeps a rolling
/// per-player event log for the replay window.
/// </summary>
public class CombatEventCapture : IDisposable {
    private readonly Plugin plugin;
    private readonly Dictionary<uint, List<DamageEvent>> combatEvents = new();

    private unsafe delegate void ProcessPacketActionEffectDelegate(
        uint casterEntityId, Character* casterPtr, Vector3* targetPos, ActionEffectHandler.Header* header,
        ActionEffectHandler.TargetEffects* effects, GameObjectId* targetEntityIds);

    private delegate void ProcessPacketActorControlDelegate(
        uint category, uint eventId, uint param1, uint param2, uint param3, uint param4, uint param5, uint param6,
        uint param7, uint param8, ulong targetId, byte param9);

    private readonly Hook<ProcessPacketActionEffectDelegate> processPacketActionEffectHook;

    [Signature("E8 ?? ?? ?? ?? 0F B7 0B 83 E9 64", DetourName = nameof(ProcessPacketActorControlDetour))]
    private readonly Hook<ProcessPacketActorControlDelegate> processPacketActorControlHook = null!;

    public event Action<DeathRecord>? DeathDetected;

    public unsafe CombatEventCapture(Plugin plugin) {
        this.plugin = plugin;

        Service.GameInteropProvider.InitializeFromAttributes(this);

        processPacketActionEffectHook =
            Service.GameInteropProvider.HookFromSignature<ProcessPacketActionEffectDelegate>(
                ActionEffectHandler.Addresses.Receive.String, ProcessPacketActionEffectDetour);
        processPacketActionEffectHook.Enable();
        processPacketActorControlHook.Enable();
    }

    public List<DamageEvent> GetRecentEvents(uint playerId, TimeSpan window) {
        var cutoff = DateTime.Now - window;
        return combatEvents.TryGetValue(playerId, out var list)
            ? list.Where(e => e.Time >= cutoff).ToList()
            : new List<DamageEvent>();
    }

    public void Cleanup(TimeSpan window) {
        var cutoff = DateTime.Now - window;
        foreach (var (id, list) in combatEvents) {
            list.RemoveAll(e => e.Time < cutoff);
            if (list.Count == 0)
                combatEvents.Remove(id);
        }
    }

    private unsafe void ProcessPacketActionEffectDetour(
        uint casterEntityId, Character* casterPtr, Vector3* targetPos, ActionEffectHandler.Header* effectHeader,
        ActionEffectHandler.TargetEffects* effectArray, GameObjectId* targetEntityIds) {
        processPacketActionEffectHook.Original(casterEntityId, casterPtr, targetPos, effectHeader, effectArray, targetEntityIds);

        try {
            if (effectHeader->NumTargets == 0)
                return;

            var actionId = (ActionType)effectHeader->ActionType switch {
                ActionType.Mount => 0xD000000 + effectHeader->ActionId,
                ActionType.Item => 0x2000000 + effectHeader->ActionId,
                _ => effectHeader->SpellId,
            };
            Action? action = null;
            string? source = null;

            for (var i = 0; i < effectHeader->NumTargets; i++) {
                var actionTargetId = (uint)(targetEntityIds[i] & uint.MaxValue);
                if (Service.ObjectTable.SearchById(actionTargetId) is not IPlayerCharacter)
                    continue;
                for (var j = 0; j < 8; j++) {
                    ref var actionEffect = ref effectArray[i].Effects[j];
                    if (actionEffect.Type == 0)
                        continue;
                    uint amount = actionEffect.Value;
                    if ((actionEffect.Param4 & 0x40) == 0x40)
                        amount += (uint)actionEffect.Param3 << 16;

                    action ??= Service.DataManager.GetExcelSheet<Action>().GetRowOrDefault(actionId);
                    source ??= casterPtr->NameString;

                    switch ((ActionEffectType)actionEffect.Type) {
                        case ActionEffectType.Miss:
                        case ActionEffectType.Damage:
                        case ActionEffectType.BlockedDamage:
                        case ActionEffectType.ParriedDamage:
                            AddEvent(actionTargetId, new DamageEvent {
                                Time = DateTime.Now,
                                TargetId = actionTargetId,
                                Source = source,
                                Amount = amount,
                                Action = action?.ActionCategory.RowId == 1 ? "Auto-attack" : action?.Name.ExtractText() ?? string.Empty,
                                Icon = (uint)(action?.Icon ?? 0),
                                Crit = (actionEffect.Param0 & 0x20) == 0x20,
                                DirectHit = (actionEffect.Param0 & 0x40) == 0x40,
                                DamageType = (DamageType)(actionEffect.Param1 & 0xF),
                                Parried = actionEffect.Type == (int)ActionEffectType.ParriedDamage,
                                Blocked = actionEffect.Type == (int)ActionEffectType.BlockedDamage,
                                Kind = EventKind.Damage,
                            });
                            break;
                        case ActionEffectType.Heal:
                            AddEvent(actionTargetId, new DamageEvent {
                                Time = DateTime.Now,
                                TargetId = actionTargetId,
                                Source = source,
                                Amount = amount,
                                Action = action?.Name.ExtractText() ?? string.Empty,
                                Icon = (uint)(action?.Icon ?? 0),
                                Crit = (actionEffect.Param1 & 0x20) == 0x20,
                                Kind = EventKind.Heal,
                            });
                            break;
                    }
                }
            }
        } catch (Exception e) {
            Service.PluginLog.Error(e, "DeathViewer: error in ActionEffect detour");
        }
    }

    private void ProcessPacketActorControlDetour(
        uint entityId, uint category, uint param1, uint param2, uint param3, uint param4, uint param5, uint param6,
        uint param7, uint param8, ulong targetId, byte param9) {
        processPacketActorControlHook.Original(entityId, category, param1, param2, param3, param4, param5, param6,
            param7, param8, targetId, param9);

        try {
            if (Service.ObjectTable.SearchById(entityId) is not IPlayerCharacter p)
                return;

            switch ((ActorControlCategory)category) {
                case ActorControlCategory.DoT:
                    AddEvent(entityId, new DamageEvent {
                        Time = DateTime.Now, TargetId = entityId, Source = p.Name.TextValue, Amount = param2,
                        Action = "DoT", Kind = EventKind.DoT,
                    });
                    break;
                case ActorControlCategory.HoT:
                    if (param1 != 0) {
                        var status = Service.DataManager.GetExcelSheet<Status>().GetRowOrDefault(param1);
                        AddEvent(entityId, new DamageEvent {
                            Time = DateTime.Now, TargetId = entityId, Source = p.Name.TextValue, Amount = param2,
                            Action = status?.Name.ExtractText() ?? string.Empty,
                            Icon = (uint)(status?.Icon ?? 0),
                            Crit = param4 == 1,
                            Kind = EventKind.HoT,
                        });
                    }

                    break;
                case ActorControlCategory.Death: {
                    if (combatEvents.Remove(entityId, out var events)) {
                        var death = new DeathRecord {
                            PlayerId = entityId,
                            PlayerName = p.Name.TextValue,
                            TimeOfDeath = DateTime.Now,
                            Events = events,
                        };
                        DeathDetected?.Invoke(death);
                    }

                    break;
                }
            }
        } catch (Exception e) {
            Service.PluginLog.Error(e, "DeathViewer: error in ActorControl detour");
        }
    }

    private void AddEvent(uint playerId, DamageEvent e) {
        if (!combatEvents.TryGetValue(playerId, out var list))
            combatEvents[playerId] = list = new List<DamageEvent>();
        list.Add(e);
    }

    public void Dispose() {
        processPacketActionEffectHook.Dispose();
        processPacketActorControlHook.Dispose();
    }
}
