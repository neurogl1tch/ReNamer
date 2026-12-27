using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace ReNamer;

internal static class PetOwner
{
    public static unsafe PlayerAlias? GetAlias(IGameObject? pet, IObjectTable objects, TextMask mask)
    {
        if (pet == null || pet.ObjectKind is not (ObjectKind.Companion or ObjectKind.BattleNpc))
            return null;

        var owner = objects.SearchByEntityId(pet.OwnerId) as IPlayerCharacter;
        // У миньонов ID владельца также хранится в поле CompanionOwnerId.
        if (owner == null && pet.ObjectKind == ObjectKind.Companion && pet.Address != 0)
            owner = objects.SearchByEntityId(((Companion*)pet.Address)->CompanionOwnerId) as IPlayerCharacter;
        if (owner == null)
            return null;
        if (owner.GameObjectId == mask.ObjectId)
            return new PlayerAlias(mask.Name, mask.World, mask.DisplayName);
        if (!owner.HomeWorld.IsValid)
            return null;

        var name = owner.Name.TextValue;
        var world = owner.HomeWorld.Value.Name.ExtractText();
        return mask.FindPlayerAlias(name, world) is { } alias ? new PlayerAlias(name, world, alias) : null;
    }
}
