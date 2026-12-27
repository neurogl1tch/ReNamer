using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace ReNamer;

internal sealed class ConfigWindow(Plugin plugin) : Window("ReNamer")
{
    private string playerName = "";
    private string playerWorld = "";
    private string playerAlias = "";
    private PlayerAlias? editing;
    private CompanyAlias companyDraft = new("", "", "", "", "");
    private CompanyAlias? editingCompany;
    private string? companyStatus;
    private PlayerCompanyAlias playerCompanyDraft = new("", "", "", "");
    private PlayerCompanyAlias? editingPlayerCompany;
    private string? playerCompanyStatus;

    public override void Draw()
    {
        var config = plugin.Config;
        var enabled = config.Enabled;
        var mode = config.Hide ? 1 : 0;
        var firstName = config.FirstName ?? "";
        var lastName = config.LastName ?? "";
        var world = config.World ?? "";
        var namePlate = config.NamePlate;
        var chat = config.Chat;
        var party = config.Party;
        var other = config.OtherUi;

        var changed = ImGui.Checkbox("Включено", ref enabled);
        changed |= ImGui.Combo("Режим", ref mode, "Заменять на мои значения\0Скрывать полностью\0");

        ImGui.BeginDisabled(mode == 1);
        changed |= ImGui.InputText("Новое имя", ref firstName, 65);
        changed |= ImGui.InputText("Новая фамилия", ref lastName, 65);
        changed |= ImGui.InputText("Новое название мира", ref world, 129);
        ImGui.EndDisabled();

        ImGui.Separator();
        changed |= ImGui.Checkbox("Неймплейт", ref namePlate);
        changed |= ImGui.Checkbox("Чат", ref chat);
        ImGui.BeginDisabled(!plugin.UiHookAvailable);
        changed |= ImGui.Checkbox("Пати и альянс", ref party);
        changed |= ImGui.Checkbox("Остальной интерфейс", ref other);
        ImGui.EndDisabled();
        if (!plugin.UiHookAvailable)
            ImGui.TextWrapped("Хук интерфейса недоступен. Подробности в /xllog.");

        if (ImGui.Button("Сбросить настройки"))
        {
            ClearAliasEditor();
            ClearCompanyEditor();
            ClearPlayerCompanyEditor();
            plugin.Apply(new Configuration());
        }
        else if (changed)
        {
            plugin.Apply(config with
            {
                Enabled = enabled,
                Hide = mode == 1,
                FirstName = firstName,
                LastName = lastName,
                World = world,
                NamePlate = namePlate,
                Chat = chat,
                Party = party,
                OtherUi = other,
            });
        }

        if (ImGui.CollapsingHeader("Псевдонимы других игроков"))
            DrawPlayerAliases(plugin.Config);
        if (ImGui.CollapsingHeader("Псевдонимы FC"))
            DrawCompanyAliases(plugin.Config);
        if (ImGui.CollapsingHeader("Персональные псевдонимы FC"))
            DrawPlayerCompanyAliases(plugin.Config);
    }

    private void DrawPlayerCompanyAliases(Configuration config)
    {
        var rules = (config.PlayerCompanyAliases ?? []).OfType<PlayerCompanyAlias>().ToArray();
        if (ImGui.Button("Мой персонаж##playerCompany"))
            FillPlayerCompany(self: true);
        ImGui.SameLine();
        if (ImGui.Button("Из цели##playerCompany"))
            FillPlayerCompany(self: false);
        if (playerCompanyStatus != null)
            ImGui.TextWrapped(playerCompanyStatus);

        var player = playerCompanyDraft.PlayerName ?? "";
        var world = playerCompanyDraft.HomeWorld ?? "";
        var name = playerCompanyDraft.DisplayName ?? "";
        var tag = playerCompanyDraft.DisplayTag ?? "";
        ImGui.InputText("Имя персонажа##playerCompany", ref player, 129);
        ImGui.InputText("Домашний мир##playerCompany", ref world, 65);
        ImGui.InputText("Название FC у персонажа##playerCompany", ref name, 129);
        ImGui.InputText("Тег FC у персонажа##playerCompany", ref tag, 129);
        playerCompanyDraft = new PlayerCompanyAlias(player, world, name, tag);
        var proposed = new PlayerCompanyAlias(player.Trim(), world.Trim(), name.Trim(), tag.Trim());
        var duplicate = rules.Any(rule => rule != editingPlayerCompany &&
            CompanyMasks.SamePlayer(rule, proposed.PlayerName, proposed.HomeWorld));

        ImGui.BeginDisabled(duplicate || !CompanyMasks.IsValid(proposed));
        if (ImGui.Button("Сохранить персональный псевдоним FC"))
        {
            rules = rules.Where(rule => rule != editingPlayerCompany).Append(proposed).ToArray();
            config = config with { PlayerCompanyAliases = rules };
            plugin.Apply(config);
            ClearPlayerCompanyEditor();
        }
        ImGui.EndDisabled();
        if (editingPlayerCompany != null)
        {
            ImGui.SameLine();
            if (ImGui.Button("Отмена##playerCompany"))
                ClearPlayerCompanyEditor();
        }
        if (duplicate)
            ImGui.TextWrapped("Для этого персонажа уже есть правило. Нажмите «Изменить» в списке.");
        ImGui.TextWrapped("Пустое поле берётся из общего правила FC или из игры.");

        for (var index = 0; index < rules.Length; index++)
        {
            var rule = rules[index];
            ImGui.PushID($"playerCompany{index}");
            if (ImGui.SmallButton("Изменить"))
            {
                playerCompanyDraft = editingPlayerCompany = rule;
                playerCompanyStatus = null;
            }
            ImGui.SameLine();
            var remove = ImGui.SmallButton("Удалить");
            ImGui.SameLine();
            ImGui.TextUnformatted($"{rule.PlayerName}@{rule.HomeWorld} → {rule.DisplayName} {rule.DisplayTag}");
            ImGui.PopID();

            if (remove)
            {
                plugin.Apply(config with { PlayerCompanyAliases = rules.Where((_, position) => position != index).ToArray() });
                if (editingPlayerCompany == rule)
                    ClearPlayerCompanyEditor();
                break;
            }
        }

        void FillPlayerCompany(bool self)
        {
            var source = plugin.GetPlayerCompanyEditorTarget(self);
            if (source == null)
            {
                playerCompanyStatus = self ? "Локальный персонаж недоступен." : "Выберите персонажа в игре.";
                return;
            }

            editingPlayerCompany = rules.FirstOrDefault(rule =>
                CompanyMasks.SamePlayer(rule, source.PlayerName, source.HomeWorld));
            playerCompanyDraft = editingPlayerCompany ?? source;
            playerCompanyStatus = null;
        }
    }

    private void ClearPlayerCompanyEditor()
    {
        playerCompanyDraft = new PlayerCompanyAlias("", "", "", "");
        editingPlayerCompany = null;
        playerCompanyStatus = null;
    }

    private void DrawCompanyAliases(Configuration config)
    {
        if (ImGui.Button("Моя FC"))
            FillCompany(plugin.GetOwnCompany(), "Данные своей FC недоступны.");
        ImGui.SameLine();
        if (ImGui.Button("FC цели"))
            FillCompany(plugin.GetTargetCompany(), "Выберите персонажа с FC.");
        ImGui.SameLine();
        if (ImGui.Button("Из профиля FC"))
            FillCompany(plugin.GetOpenCompanyProfile(), "Откройте профиль нужной FC.");
        if (companyStatus != null)
            ImGui.TextWrapped(companyStatus);

        var name = companyDraft.Name ?? "";
        var world = companyDraft.HomeWorld ?? "";
        var tag = companyDraft.Tag ?? "";
        var displayName = companyDraft.DisplayName ?? "";
        var displayTag = companyDraft.DisplayTag ?? "";
        ImGui.InputText("Текущее название FC", ref name, 129);
        ImGui.InputText("Мир FC", ref world, 65);
        ImGui.InputText("Текущий тег FC", ref tag, 65);
        ImGui.InputText("Новое название FC", ref displayName, 129);
        ImGui.InputText("Новый тег FC", ref displayTag, 65);
        companyDraft = new CompanyAlias(name, world, tag, displayName, displayTag);
        var proposed = new CompanyAlias(name.Trim(), world.Trim(), tag.Trim(), displayName.Trim(), displayTag.Trim());
        var companies = (config.CompanyAliases ?? []).OfType<CompanyAlias>().ToArray();
        var duplicate = companies.Any(item => item != editingCompany && SameCompany(item, proposed));

        ImGui.BeginDisabled(duplicate || !CompanyMasks.IsValid(proposed));
        if (ImGui.Button("Сохранить псевдоним FC"))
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
            if (ImGui.Button("Отмена##company"))
                ClearCompanyEditor();
        }
        if (duplicate)
            ImGui.TextWrapped("Для этого тега и мира уже есть правило. Нажмите «Изменить» в списке.");
        ImGui.TextWrapped("Пустое новое поле сохраняет исходное название или тег.");

        for (var index = 0; index < companies.Length; index++)
        {
            var entry = companies[index];
            ImGui.PushID($"company{index}");
            if (ImGui.SmallButton("Изменить"))
            {
                companyDraft = editingCompany = entry;
                companyStatus = null;
            }
            ImGui.SameLine();
            var remove = ImGui.SmallButton("Удалить");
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

    private void DrawPlayerAliases(Configuration config)
    {
        var target = plugin.GetTargetForAlias();
        ImGui.BeginDisabled(target == null);
        if (ImGui.Button("Заполнить из цели") && target != null)
        {
            playerName = target.Name;
            playerWorld = target.HomeWorld;
            editing = (config.PlayerAliases ?? []).FirstOrDefault(
                item => item != null && SameCharacter(item, playerName, playerWorld));
            playerAlias = editing?.Alias ?? "";
        }
        ImGui.EndDisabled();

        ImGui.InputText("Имя персонажа", ref playerName, 65);
        ImGui.InputText("Домашний мир", ref playerWorld, 65);
        ImGui.InputText("Псевдоним", ref playerAlias, 129);

        var name = playerName.Trim();
        var world = playerWorld.Trim();
        var alias = playerAlias.Trim();
        var aliases = (config.PlayerAliases ?? []).OfType<PlayerAlias>().ToArray();
        var proposed = new PlayerAlias(name, world, alias);
        var duplicate = aliases.Any(item => item != editing && SameCharacter(item, name, world));
        ImGui.BeginDisabled(!TextMask.IsValidAlias(proposed) || duplicate);
        if (ImGui.Button("Сохранить псевдоним"))
        {
            var next = aliases.Where(item => item != editing).Append(proposed).ToArray();
            ApplyAliases(config, next);
            ClearAliasEditor();
            aliases = next;
        }
        ImGui.EndDisabled();
        if (duplicate)
            ImGui.TextUnformatted("У персонажа уже есть правило. Нажмите «Изменить» в списке.");
        if (editing != null)
        {
            ImGui.SameLine();
            if (ImGui.Button("Отмена"))
                ClearAliasEditor();
        }

        for (var index = 0; index < aliases.Length; index++)
        {
            var entry = aliases[index];
            ImGui.PushID(index);
            if (ImGui.SmallButton("Изменить"))
            {
                editing = entry;
                playerName = entry.Name;
                playerWorld = entry.HomeWorld;
                playerAlias = entry.Alias;
            }
            ImGui.SameLine();
            var remove = ImGui.SmallButton("Удалить");
            ImGui.SameLine();
            ImGui.TextUnformatted($"{entry.Name}@{entry.HomeWorld} → {entry.Alias}");
            ImGui.PopID();

            if (remove)
            {
                ApplyAliases(config, aliases.Where((_, position) => position != index).ToArray());
                if (editing == entry)
                    ClearAliasEditor();
                break;
            }
        }
    }

    private void ApplyAliases(Configuration config, PlayerAlias[] aliases) =>
        plugin.Apply(config with { PlayerAliases = aliases });

    private void ClearAliasEditor()
    {
        editing = null;
        playerName = playerWorld = playerAlias = "";
    }

    private static bool SameCharacter(PlayerAlias entry, string name, string world) =>
        string.Equals(entry.Name, name, StringComparison.Ordinal) &&
        string.Equals(entry.HomeWorld, world, StringComparison.OrdinalIgnoreCase);
}
