namespace Qx.Model.Wired;

internal static class WiredFormRules
{
    internal const string DarkenLevelsVariable = "wired.furni_highlight.darken_levels";

    private const int white = 16777215;
    private static readonly int[] highlight_colors =
    [
        16777215, 16772910, 16758528, 16747008, 16734774, 16724016, 16724855, 16733627, 15741144, 12076287, 7883007,
        4611327, 2395391, 2146303, 2156016, 1628592, 2149480, 5300272, 10546464, 16557530, 12291417
    ];
    private static readonly int[] default_darken_levels = [0, 10, 20, 30, 40, 50, 60, 70, 80, 90, 100];
    private static readonly int[] glow_strengths = [0, 100];
    private static readonly int[] tint_strengths = [0, 25, 50, 75, 100];
    private static readonly int[] brighten_strengths = [0, 38];

    internal static readonly IReadOnlyList<int> SpeechVisibilityPalette = Array.AsReadOnly(
        [0x64B676, 0x66CEEA, 0xF3BE77, 0xB39F5B, 0xEF8CCF, 0xF39CA1, 0xDD88CC, 0x4FCB33, 0xE5E6EF]);

    internal static IReadOnlyList<int> DarkenLevels(string? configured) =>
        configured is null
            ? default_darken_levels
            : Array.AsReadOnly(configured.Split(',', StringSplitOptions.TrimEntries)
                .Select(level => int.TryParse(level, out int value) ? value : 0).ToArray());

    internal static void Check(WiredForm form, IReadOnlyList<int>? darken_levels = null, bool colors = true)
    {
        ArgumentNullException.ThrowIfNull(form);
        switch (form)
        {
            case WiredSetFurniHighlightActionForm highlight:
                check_highlight(highlight, darken_levels ?? default_darken_levels, colors);
                break;
            case WiredUiInputReceivedTriggerForm ui_input:
                check_ui_input(ui_input);
                break;
            case WiredCameraFxActionForm camera_fx:
                check_camera_fx(camera_fx);
                break;
            case WiredControlUserCameraActionForm camera_control:
                check_control_user_camera(camera_control);
                break;
            case WiredSetSpeechVisibilityActionForm speech_visibility:
                check_speech_visibility(speech_visibility);
                break;
            case WiredPlayTraxSoundActionForm trax:
                check_play_trax_sound(trax);
                break;
            case WiredContextMenuItemAddonForm context_menu:
                check_context_menu_item(context_menu);
                break;
        }
    }

    private static void check_highlight(WiredSetFurniHighlightActionForm form, IReadOnlyList<int> darken_levels, bool colors)
    {
        switch (form.HighlightType)
        {
            case WiredHighlightTypeOption.Darken:
                if (!darken_levels.Any(level => level > 0))
                    throw new ArgumentException($"Darken is disabled by this hotel ({DarkenLevelsVariable} has no level above 0).");
                if (form.ColorRgb != 0)
                    form.ColorRgb = 0;
                require_strength(form, darken_levels, "Darken");
                break;
            case WiredHighlightTypeOption.Brighten:
                if (form.Animation != WiredAnimationOption.Pulse)
                    throw new ArgumentException("Brighten only supports the pulse animation.");
                if (form.ColorRgb != white)
                    form.ColorRgb = white;
                require_strength(form, brighten_strengths, "Brighten");
                break;
            case WiredHighlightTypeOption.ColorTint:
                require_strength(form, tint_strengths, "Color tint");
                if (colors)
                    require_color(form, highlight_colors.Skip(1));
                break;
            case WiredHighlightTypeOption.Outline or WiredHighlightTypeOption.SoftGlow or WiredHighlightTypeOption.NeonAura:
                require_strength(form, glow_strengths, form.HighlightType.ToString());
                if (colors)
                    require_color(form, highlight_colors);
                break;
        }
    }

    private static void require_strength(WiredSetFurniHighlightActionForm form, IEnumerable<int> allowed, string type)
    {
        int[] values = allowed.Distinct().Order().ToArray();
        if (!values.Contains(form.Strength))
            throw new ArgumentException($"{type} highlight strength must be one of {string.Join(", ", values)}; got {form.Strength}.");
    }

    private static void require_color(WiredSetFurniHighlightActionForm form, IEnumerable<int> palette)
    {
        IReadOnlySet<string> edited = form.EditedControls;
        if (!edited.Contains("color_rgb") && !edited.Contains("highlight_type"))
            return;
        int color = form.ColorRgb;
        if (palette.Contains(color) || form.GetDefaultField("color_rgb")?.Integer == color)
            return;
        throw new ArgumentException($"Highlight color 0x{color:X6} is not in the client palette: {string.Join(", ", palette.Select(value => "0x" + value.ToString("X6")))}.");
    }

    private static void check_ui_input(WiredUiInputReceivedTriggerForm form)
    {
        if (string.IsNullOrEmpty(form.InputPaths))
            return;
        string[] parts = form.InputPaths.Split('\t');
        if (parts.Length > 10)
            throw new ArgumentException("UI input trigger accepts at most 10 input paths.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string part in parts)
        {
            if (string.IsNullOrEmpty(part) || !seen.Add(part))
                throw new ArgumentException("UI input paths must be non-empty and distinct.");
        }
    }

    private static void check_camera_fx(WiredCameraFxActionForm form)
    {
        bool supports_stay_active = form.EffectType is WiredCameraFxTypeOption.Poison
            or WiredCameraFxTypeOption.Dizzy
            or WiredCameraFxTypeOption.LowHealth
            or WiredCameraFxTypeOption.Blur;
        int duration = form.DurationMilliseconds;
        if (duration is > 0 and < 1000)
            throw new ArgumentException("Camera FX duration must be 0 (stay active, where supported) or between 1000 and 60000 milliseconds.");
        if (duration == 0 && !supports_stay_active &&
            (form.EditedControls.Contains("duration_milliseconds") || form.GetDefaultField("duration_milliseconds") is not null))
        {
            throw new ArgumentException($"Camera FX type {form.EffectType} does not support stay-active duration (0); use 1000..60000 milliseconds.");
        }
    }

    private static void check_control_user_camera(WiredControlUserCameraActionForm form)
    {
        if (form.AllowChat && !form.KeepRoomSpeechVisible)
            throw new ArgumentException("AllowChat requires KeepRoomSpeechVisible to be enabled.");
    }

    private static void check_speech_visibility(WiredSetSpeechVisibilityActionForm form)
    {
        if (form.ActionDelay is { } delay && delay != 0)
            throw new ArgumentException("SetSpeechVisibility does not support action delay (ActionDelay must be 0).");
    }

    private static void check_play_trax_sound(WiredPlayTraxSoundActionForm form)
    {
        if ((form.EditedControls.Contains("pack_id") || form.PackId != 0) &&
            form.PackId is not ((>= 1 and <= 72) or 80 or 81))
        {
            throw new ArgumentException($"Invalid Trax pack ID {form.PackId}; valid pack IDs are 1..72, 80, and 81.");
        }
    }

    private static void check_context_menu_item(WiredContextMenuItemAddonForm form)
    {
        string button_id = form.ButtonId;
        if (button_id.Length > 0 && (button_id.Length > 32 || !button_id.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')))
            throw new ArgumentException("Context menu button_id must be 1..32 ASCII letters, digits or underscores.");
        string button_text = form.ButtonText;
        if (button_text.Length > 100 || button_text.IndexOfAny(['\t', '\r', '\n']) >= 0)
            throw new ArgumentException("Context menu button_text must be a single line of at most 100 characters.");
        if (button_id.Length > 0 && string.IsNullOrWhiteSpace(button_text) &&
            (form.EditedControls.Contains("button_id") || form.EditedControls.Contains("button_text") || form.GetDefaultField("source_type") is not null))
        {
            throw new ArgumentException("Context menu button_text must be non-empty when button_id is set.");
        }
        for (int index = 0; index < 3; index++)
        {
            check_context_menu_predicate(form.SourceType, form.GetVisibilityCondition(index), $"visibility_{index + 1}");
            check_context_menu_predicate(form.SourceType, form.GetEnableCondition(index), $"enable_{index + 1}");
        }
    }

    private static void check_context_menu_predicate(WiredSourceDomain source_type, WiredContextMenuPredicate predicate, string name)
    {
        if (!predicate.Enabled)
            return;
        if (!allowed_context_menu_domain(source_type, predicate.Target))
            throw new ArgumentException($"Context menu predicate '{name}' does not allow target domain {predicate.Target} for source_type {source_type}.");
        if (predicate.Mode == WiredContextMenuConditionModeOption.Matches &&
            predicate.Operand.Source == WiredValueSource.Variable &&
            !allowed_context_menu_domain(source_type, predicate.Operand.Domain))
        {
            throw new ArgumentException($"Context menu predicate '{name}' does not allow operand domain {predicate.Operand.Domain} for source_type {source_type}.");
        }
    }

    private static bool allowed_context_menu_domain(WiredSourceDomain source_type, WiredSourceDomain domain) =>
        domain == WiredSourceDomain.Global ||
        domain == WiredSourceDomain.User ||
        (domain == WiredSourceDomain.Furniture && source_type == WiredSourceDomain.Furniture);
}
