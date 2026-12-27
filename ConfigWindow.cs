using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace ReNamer;

internal sealed class ConfigWindow(Plugin plugin) : Window("ReNamer")
{
    private string playerName = "";
    private string playerWorld = "";
    private string playerAlias = "";
    private PlayerAlias? editing;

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
    }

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
