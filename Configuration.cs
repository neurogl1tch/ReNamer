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
    public string World { get; set; } = "Hidden World";
    public bool NamePlate { get; set; } = true;
    public bool Chat { get; set; } = true;
    public bool Party { get; set; } = true;
    public bool OtherUi { get; set; } = true;
    public PlayerAlias[] PlayerAliases { get; set; } = [];
    public CompanyAlias[] CompanyAliases { get; set; } = [];
    public PlayerCompanyAlias[] PlayerCompanyAliases { get; set; } = [];
}

public enum UiLanguage
{
    English,
    Russian,
}

public sealed record PlayerAlias(string Name, string HomeWorld, string Alias);

public sealed record CompanyAlias(string Name, string HomeWorld, string Tag, string DisplayName, string DisplayTag);

public sealed record PlayerCompanyAlias(string PlayerName, string HomeWorld, string DisplayName, string DisplayTag);
