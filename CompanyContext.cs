using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;

namespace ReNamer;

internal sealed unsafe class CompanyContext(IObjectTable objects, IDataManager data)
{
    public CompanyAlias? ReadOwn()
    {
        var local = objects.LocalPlayer;
        if (local == null)
            return null;

        var own = AgentFreeCompany.Instance();
        var proxy = own == null ? null : own->InfoProxyFreeCompany;
        var name = proxy != null && proxy->Id != 0 && proxy->HomeWorldId == local.HomeWorld.RowId
            ? proxy->NameString : "";
        return ReadCharacter(local, name);
    }

    public CompanyAlias? ReadProfile()
    {
        var profile = AgentFreeCompanyProfile.Instance();
        if (profile == null || !profile->IsAgentActive() || profile->World == 0 ||
            !data.GetExcelSheet<World>().TryGetRow(profile->World, out var world))
            return null;

        var name = profile->Name.ToString();
        var tag = profile->Tag.ToString();
        return string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(tag)
            ? null : new CompanyAlias(name, world.Name.ExtractText(), tag, "", "");
    }

    public static bool IsInspectActive()
    {
        var inspect = AgentInspect.Instance();
        return inspect != null && inspect->IsAgentActive() && !inspect->IsBuddyInspect && inspect->FreeCompany.Id != 0;
    }

    public (CompanyAlias Company, string PlayerName)? ReadInspect()
    {
        var inspect = AgentInspect.Instance();
        if (inspect == null || inspect->IsBuddyInspect || inspect->FreeCompany.Id == 0 ||
            objects.SearchByEntityId(inspect->CurrentEntityId) is not IPlayerCharacter character)
            return null;

        var company = ReadCharacter(character, inspect->FreeCompany.GuildName.ToString());
        return company == null ? null : (company, character.Name.TextValue);
    }

    public static CompanyAlias? ReadCharacter(IPlayerCharacter player, string name = "")
    {
        var tag = player.CompanyTag.TextValue;
        return player.HomeWorld.IsValid && !string.IsNullOrWhiteSpace(tag)
            ? new CompanyAlias(name, player.HomeWorld.Value.Name.ExtractText(), tag, "", "") : null;
    }
}
