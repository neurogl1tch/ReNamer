using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace ReNamer;

internal sealed class ConfigWindow(Plugin plugin) : Window("ReNamer (Beta)###ReNamer")
{
    private sealed record PlayerEdit(string Name, string World, string Alias = "", string CompanyName = "", string CompanyTag = "")
    {
        public bool IsFor(string name, string world) =>
            Name == name && string.Equals(World, world, StringComparison.OrdinalIgnoreCase);
    }

    private PlayerEdit playerDraft = new("", "");
    private PlayerEdit? editingPlayer;
    private PlayerAlias? ownCharacter;
    private string ownCompanyName = "";
    private string ownCompanyTag = "";
    private CompanyAlias companyDraft = new("", "", "", "", "");
    private CompanyAlias? editingCompany;
    private string? companyStatus;
    private UiLanguage language;

    private string T(string english, string russian) => language == UiLanguage.Russian ? russian : english;

    public override void Draw()
    {
        var config = plugin.Config;
        language = config.Language == UiLanguage.Russian ? UiLanguage.Russian : UiLanguage.English;
        var selectedLanguage = (int)language;
        var changed = ImGui.Combo(T("Language###language", "Язык###language"), ref selectedLanguage, "English\0Русский\0");
        if (changed)
        {
            language = (UiLanguage)selectedLanguage;
            companyStatus = null;
        }

        var enabled = config.Enabled;
        var mode = config.Hide ? 1 : 0;
        var firstName = config.FirstName ?? "";
        var lastName = config.LastName ?? "";
        var world = config.World ?? "";
        var namePlate = config.NamePlate;
        var chat = config.Chat;
        var party = config.Party;
        var other = config.OtherUi;

        changed |= ImGui.Checkbox(T("Enabled", "Включено"), ref enabled);
        changed |= ImGui.Combo(T("Mode", "Режим"), ref mode,
            T("Use my aliases\0Hide my name and world\0", "Заменять на мои значения\0Скрывать полностью\0"));

        ImGui.BeginDisabled(mode == 1);
        changed |= ImGui.InputText(T("New first name", "Новое имя"), ref firstName, 65);
        changed |= ImGui.InputText(T("New last name", "Новая фамилия"), ref lastName, 65);
        ImGui.EndDisabled();
        var local = plugin.GetLocalAliasTarget();
        var ownCompanyChanged = DrawOwnCompanyFields(config, local, out var ownCompanyRules);
        ImGui.BeginDisabled(mode == 1);
        changed |= ImGui.InputText(T("New home world name", "Новое название мира"), ref world, 129);
        ImGui.EndDisabled();

        ImGui.Separator();
        changed |= ImGui.Checkbox(T("Nameplates", "Неймплейт"), ref namePlate);
        changed |= ImGui.Checkbox(T("Chat", "Чат"), ref chat);
        ImGui.BeginDisabled(!plugin.UiHookAvailable);
        changed |= ImGui.Checkbox(T("Party and alliance", "Пати и альянс"), ref party);
        changed |= ImGui.Checkbox(T("Other interface elements", "Остальной интерфейс"), ref other);
        ImGui.EndDisabled();
        if (!plugin.UiHookAvailable)
            ImGui.TextWrapped(T("The interface hook is unavailable. See /xllog for details.",
                "Хук интерфейса недоступен. Подробности в /xllog."));

        if (ImGui.Button(T("Reset settings", "Сбросить настройки")))
        {
            ClearAliasEditor();
            ClearCompanyEditor();
            ownCharacter = null;
            ownCompanyName = ownCompanyTag = "";
            plugin.Apply(new Configuration());
        }
        else if (changed || ownCompanyChanged)
        {
            plugin.Apply(config with
            {
                Language = language,
                Enabled = enabled,
                Hide = mode == 1,
                FirstName = firstName,
                LastName = lastName,
                World = world,
                NamePlate = namePlate,
                Chat = chat,
                Party = party,
                OtherUi = other,
                PlayerCompanyAliases = ownCompanyRules,
            });
        }

        if (ImGui.CollapsingHeader(T("Other player aliases###playerAliases", "Псевдонимы других игроков###playerAliases")))
            DrawPlayerAliases(plugin.Config, local);
        if (ImGui.CollapsingHeader(T("Free Company aliases###companyAliases", "Псевдонимы FC###companyAliases")))
            DrawCompanyAliases(plugin.Config);
    }

    private bool DrawOwnCompanyFields(Configuration config, PlayerAlias? local, out PlayerCompanyAlias[] rules)
    {
        rules = config.PlayerCompanyAliases ?? [];
        if (ownCharacter != local)
        {
            ownCharacter = local;
            var saved = local == null ? null : rules.OfType<PlayerCompanyAlias>().FirstOrDefault(
                item => CompanyMasks.SamePlayer(item, local.Name, local.HomeWorld));
            ownCompanyName = saved?.DisplayName ?? "";
            ownCompanyTag = saved?.DisplayTag ?? "";
        }

        ImGui.BeginDisabled(local == null);
        var changed = ImGui.InputText(T("New FC name##own", "Новое название FC##own"), ref ownCompanyName, 129);
        changed |= ImGui.InputText(T("New FC tag##own", "Новый тег FC##own"), ref ownCompanyTag, 129);
        ImGui.EndDisabled();
        if (!changed || local == null)
            return false;

        var proposed = new PlayerCompanyAlias(local.Name, local.HomeWorld, ownCompanyName.Trim(), ownCompanyTag.Trim());
        var remove = proposed.DisplayName.Length == 0 && proposed.DisplayTag.Length == 0;
        if (!remove && !CompanyMasks.IsValid(proposed))
            return false;

        var otherRules = rules.OfType<PlayerCompanyAlias>()
            .Where(item => !CompanyMasks.SamePlayer(item, local.Name, local.HomeWorld));
        rules = (remove ? otherRules : otherRules.Append(proposed)).ToArray();
        return true;
    }

    private void DrawCompanyAliases(Configuration config)
    {
        if (ImGui.Button(T("My FC", "Моя FC")))
            FillCompany(plugin.GetOwnCompany(), T("Your Free Company details are unavailable.", "Данные своей FC недоступны."));
        ImGui.SameLine();
        if (ImGui.Button(T("Target's FC", "FC цели")))
            FillCompany(plugin.GetTargetCompany(), T("Select a character in a Free Company.", "Выберите персонажа с FC."));
        ImGui.SameLine();
        if (ImGui.Button(T("From FC profile", "Из профиля FC")))
            FillCompany(plugin.GetOpenCompanyProfile(), T("Open the Free Company's profile first.", "Откройте профиль нужной FC."));
        if (companyStatus != null)
            ImGui.TextWrapped(companyStatus);

        var name = companyDraft.Name ?? "";
        var world = companyDraft.HomeWorld ?? "";
        var tag = companyDraft.Tag ?? "";
        var displayName = companyDraft.DisplayName ?? "";
        var displayTag = companyDraft.DisplayTag ?? "";
        ImGui.InputText(T("Current FC name", "Текущее название FC"), ref name, 129);
        ImGui.InputText(T("FC home world", "Мир FC"), ref world, 65);
        ImGui.InputText(T("Current FC tag", "Текущий тег FC"), ref tag, 65);
        ImGui.InputText(T("New FC name", "Новое название FC"), ref displayName, 129);
        ImGui.InputText(T("New FC tag", "Новый тег FC"), ref displayTag, 65);
        companyDraft = new CompanyAlias(name, world, tag, displayName, displayTag);
        var proposed = new CompanyAlias(name.Trim(), world.Trim(), tag.Trim(), displayName.Trim(), displayTag.Trim());
        var companies = (config.CompanyAliases ?? []).OfType<CompanyAlias>().ToArray();
        var duplicate = companies.Any(item => item != editingCompany && SameCompany(item, proposed));

        ImGui.BeginDisabled(duplicate || !CompanyMasks.IsValid(proposed));
        if (ImGui.Button(T("Save FC alias", "Сохранить псевдоним FC")))
        {
            companies = companies.Where(item => item != editingCompany).Append(proposed).ToArray();
            config = config with { CompanyAliases = companies };
            plugin.Apply(config);
            ClearCompanyEditor();
        }
        ImGui.EndDisabled();
        if (editingCompany != null)
        {
            ImGui.SameLine();
            if (ImGui.Button(T("Cancel##company", "Отмена##company")))
                ClearCompanyEditor();
        }
        if (duplicate)
            ImGui.TextWrapped(T("This tag and world already have a rule. Choose Edit in the list.",
                "Для этого тега и мира уже есть правило. Нажмите «Изменить» в списке."));
        ImGui.TextWrapped(T("Leave a new field empty to keep the original name or tag.",
            "Пустое новое поле сохраняет исходное название или тег."));

        for (var index = 0; index < companies.Length; index++)
        {
            var entry = companies[index];
            ImGui.PushID($"company{index}");
            if (ImGui.SmallButton(T("Edit", "Изменить")))
            {
                companyDraft = editingCompany = entry;
                companyStatus = null;
            }
            ImGui.SameLine();
            var remove = ImGui.SmallButton(T("Delete", "Удалить"));
            ImGui.SameLine();
            ImGui.TextUnformatted($"{entry.Name} «{entry.Tag}» @{entry.HomeWorld} → {entry.DisplayName} {entry.DisplayTag}");
            ImGui.PopID();

            if (remove)
            {
                plugin.Apply(config with { CompanyAliases = companies.Where((_, position) => position != index).ToArray() });
                if (editingCompany == entry)
                    ClearCompanyEditor();
                break;
            }
        }

        void FillCompany(CompanyAlias? source, string unavailable)
        {
            if (source == null)
            {
                companyStatus = unavailable;
                return;
            }

            editingCompany = (config.CompanyAliases ?? []).OfType<CompanyAlias>()
                .FirstOrDefault(item => SameCompany(item, source));
            companyDraft = editingCompany ?? source;
            if (source.Name.Length != 0)
                companyDraft = companyDraft with { Name = source.Name };
            companyStatus = null;
        }
    }

    private void ClearCompanyEditor()
    {
        companyDraft = new CompanyAlias("", "", "", "", "");
        editingCompany = null;
        companyStatus = null;
    }

    private static bool SameCompany(CompanyAlias left, CompanyAlias right) =>
        left.Tag == right.Tag && string.Equals(left.HomeWorld, right.HomeWorld, StringComparison.OrdinalIgnoreCase);

    private void DrawPlayerAliases(Configuration config, PlayerAlias? local)
    {
        var aliases = (config.PlayerAliases ?? []).OfType<PlayerAlias>().ToArray();
        var companies = (config.PlayerCompanyAliases ?? []).OfType<PlayerCompanyAlias>().ToArray();
        var players = aliases.Select(item => (Name: item.Name, World: item.HomeWorld))
            .Concat(companies.Select(item => (Name: item.PlayerName, World: item.HomeWorld)))
            .Where(item => !string.IsNullOrEmpty(item.Name) && !string.IsNullOrEmpty(item.World) &&
                (local == null || item.Name != local.Name ||
                    !string.Equals(item.World, local.HomeWorld, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(item => (item.Name, item.World.ToUpperInvariant())).ToArray();

        var target = plugin.GetTargetForAlias();
        ImGui.BeginDisabled(target == null);
        if (ImGui.Button(T("Fill from target", "Заполнить из цели")) && target != null)
            LoadPlayer(target.Name, target.HomeWorld);
        ImGui.EndDisabled();

        var name = playerDraft.Name;
        var world = playerDraft.World;
        var alias = playerDraft.Alias;
        var companyName = playerDraft.CompanyName;
        var companyTag = playerDraft.CompanyTag;
        ImGui.InputText(T("Character name", "Имя персонажа"), ref name, 65);
        ImGui.InputText(T("Home world", "Домашний мир"), ref world, 65);
        ImGui.InputText(T("Alias", "Псевдоним"), ref alias, 129);
        ImGui.InputText(T("New FC name##other", "Новое название FC##other"), ref companyName, 129);
        ImGui.InputText(T("New FC tag##other", "Новый тег FC##other"), ref companyTag, 129);
        playerDraft = new PlayerEdit(name, world, alias, companyName, companyTag);

        var proposed = new PlayerAlias(name.Trim(), world.Trim(), alias.Trim());
        var company = new PlayerCompanyAlias(proposed.Name, proposed.HomeWorld, companyName.Trim(), companyTag.Trim());
        var hasAlias = proposed.Alias.Length != 0;
        var hasCompany = company.DisplayName.Length != 0 || company.DisplayTag.Length != 0;
        var isLocal = local != null && SameCharacter(local, proposed.Name, proposed.HomeWorld);
        var duplicate = editingPlayer?.IsFor(proposed.Name, proposed.HomeWorld) != true &&
            (aliases.Any(item => SameCharacter(item, proposed.Name, proposed.HomeWorld)) ||
                companies.Any(item => CompanyMasks.SamePlayer(item, proposed.Name, proposed.HomeWorld)));
        var valid = (hasAlias || hasCompany) && (!hasAlias || TextMask.IsValidAlias(proposed)) &&
            (!hasCompany || CompanyMasks.IsValid(company));
        ImGui.BeginDisabled(!valid || duplicate || isLocal);
        if (ImGui.Button(T("Save aliases", "Сохранить псевдонимы")))
        {
            var original = editingPlayer ?? new PlayerEdit(proposed.Name, proposed.HomeWorld);
            var remainingAliases = aliases.Where(item => !original.IsFor(item.Name, item.HomeWorld));
            var remainingCompanies = companies.Where(item => !original.IsFor(item.PlayerName, item.HomeWorld));
            plugin.Apply(config with
            {
                PlayerAliases = (hasAlias ? remainingAliases.Append(proposed) : remainingAliases).ToArray(),
                PlayerCompanyAliases = (hasCompany ? remainingCompanies.Append(company) : remainingCompanies).ToArray(),
            });
            ClearAliasEditor();
            ImGui.EndDisabled();
            return;
        }
        ImGui.EndDisabled();
        if (duplicate)
            ImGui.TextUnformatted(T("This character already has a rule. Choose Edit in the list.",
                "У персонажа уже есть правило. Нажмите «Изменить» в списке."));
        if (isLocal)
            ImGui.TextUnformatted(T("Use the fields above for your own character.",
                "Для своего персонажа используйте поля вверху."));
        if (editingPlayer != null)
        {
            ImGui.SameLine();
            if (ImGui.Button(T("Cancel", "Отмена")))
                ClearAliasEditor();
        }

        for (var index = 0; index < players.Length; index++)
        {
            var entry = players[index];
            var row = GetPlayer(entry.Name, entry.World);
            ImGui.PushID(index);
            if (ImGui.SmallButton(T("Edit", "Изменить")))
                LoadPlayer(entry.Name, entry.World);
            ImGui.SameLine();
            var remove = ImGui.SmallButton(T("Delete", "Удалить"));
            ImGui.SameLine();
            var labels = string.Join(" · ", new[] { row.Alias, row.CompanyName, row.CompanyTag }
                .Where(label => label.Length != 0));
            ImGui.TextUnformatted($"{entry.Name}@{entry.World} → {labels}");
            ImGui.PopID();

            if (remove)
            {
                plugin.Apply(config with
                {
                    PlayerAliases = aliases.Where(item => !row.IsFor(item.Name, item.HomeWorld)).ToArray(),
                    PlayerCompanyAliases = companies.Where(item => !row.IsFor(item.PlayerName, item.HomeWorld)).ToArray(),
                });
                if (editingPlayer?.IsFor(entry.Name, entry.World) == true)
                    ClearAliasEditor();
                break;
            }
        }

        PlayerEdit GetPlayer(string character, string homeWorld)
        {
            var existingAlias = aliases.FirstOrDefault(item => SameCharacter(item, character, homeWorld));
            var existingCompany = companies.FirstOrDefault(item =>
                CompanyMasks.SamePlayer(item, character, homeWorld));
            return new PlayerEdit(character, homeWorld, existingAlias?.Alias ?? "",
                existingCompany?.DisplayName ?? "", existingCompany?.DisplayTag ?? "");
        }

        void LoadPlayer(string character, string homeWorld)
        {
            playerDraft = GetPlayer(character, homeWorld);
            editingPlayer = playerDraft;
        }
    }

    private void ClearAliasEditor()
    {
        editingPlayer = null;
        playerDraft = new PlayerEdit("", "");
    }

    private static bool SameCharacter(PlayerAlias entry, string name, string world) =>
        string.Equals(entry.Name, name, StringComparison.Ordinal) &&
        string.Equals(entry.HomeWorld, world, StringComparison.OrdinalIgnoreCase);
}
