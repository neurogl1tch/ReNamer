using Dalamud.Configuration;

namespace ReNamer;

public sealed record Configuration : IPluginConfiguration
{
    public int Version { get; set; }
    public UiLanguage Language { get; set; } = UiLanguage.English;
    public bool Enabled { get; set; }
    public bool Hide { get; set; }
    public string FirstName { get; set; } = "Hidden";
    public string LastName { get; set; } = "Player";
    public bool MaskHomeWorld { get; set; } = true;
    public bool MaskVisitedWorld { get; set; }
    public bool MaskRetainerNames { get; set; }
    public bool MaskMarketRetainerNames { get; set; }
    public bool NamePlate { get; set; } = true;
    public bool Chat { get; set; } = true;
    public bool Party { get; set; } = true;
    public bool OtherUi { get; set; } = true;
    public CharacterDetails HiddenCharacterDetails { get; set; }
    public PlayerAlias[] PlayerAliases { get; set; } = [];
    public CompanyAlias[] CompanyAliases { get; set; } = [];
    public PlayerCompanyAlias[] PlayerCompanyAliases { get; set; } = [];
}

public enum UiLanguage
{
    English,
    Russian,
}

[Flags]
public enum CharacterDetails
{
    None = 0,
    GrandCompany = 1 << 0,
    RaceClanGender = 1 << 1,
    CityState = 1 << 2,
    Nameday = 1 << 3,
    Guardian = 1 << 4,
    All = GrandCompany | RaceClanGender | CityState | Nameday | Guardian,
}

public sealed record PlayerAlias(string Name, string HomeWorld, string Alias);

public sealed record CompanyAlias(string HomeWorld, string Tag, string DisplayTag, string DisplayCompanyName = "");

public sealed record PlayerCompanyAlias(string PlayerName, string HomeWorld, string DisplayTag);
