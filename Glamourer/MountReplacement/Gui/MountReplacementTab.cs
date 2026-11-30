using Glamourer.Api.Enums;
using Glamourer.Config;
using Glamourer.Gui;
using ImSharp;
using Luna;

namespace Glamourer.MountReplacement.Gui;

public sealed class MountReplacementTab : ITab<MainTabType>
{
    private readonly MountReplacementManager _manager;
    private readonly MountReplacementApplier  _applier;
    private readonly Configuration           _config;
    private readonly MountCombo              _sourceCombo;
    private readonly MountCombo              _targetCombo;
    private          Action?                 _endAction;

    public MountReplacementTab(MountReplacementManager manager, MountReplacementApplier applier, Configuration config)
    {
        _manager     = manager;
        _applier     = applier;
        _config      = config;
        _sourceCombo = new MountCombo(manager, MountCombo.NewSourceLabel);
        _targetCombo = new MountCombo(manager, MountCombo.UnsetLabel);
    }

    public bool IsVisible
        => _config.ShowMountReplacementPanel;

    public ReadOnlySpan<byte> Label
        => "坐骑替换"u8;

    public MainTabType Identifier
        => MainTabType.MountReplacement;

    public void DrawContent()
    {
        var enabled = _manager.Enabled;
        if (Im.Checkbox("启用坐骑替换"u8, ref enabled))
            _manager.SetEnabled(enabled);
        Im.Line.Same();
        LunaStyle.DrawAlignedHelpMarker(
            "坐骑外观、尺寸和本体动作跟随目标坐骑。双方使用支持坐骑同步的 Glamourer 时，Lightless 可同步替换。"u8);
        if (_applier.ActiveStatus is { } status)
        {
            Im.Line.Same();
            Im.Text($"{status}");
        }
        Im.Separator();

        using var table = Im.Table.Begin("MountReplacementTable"u8, 4, TableFlags.RowBackground | TableFlags.ScrollY);
        if (!table)
            return;

        table.SetupScrollFreeze(0, 2);
        table.SetupColumn("##del"u8, TableColumnFlags.WidthFixed, Im.Style.FrameHeight);
        table.SetupColumn("原坐骑"u8, TableColumnFlags.WidthStretch);
        table.SetupColumn("显示为"u8, TableColumnFlags.WidthStretch);
        table.SetupColumn("启用"u8,  TableColumnFlags.WidthFixed, Im.Font.CalculateSize("启用"u8).X);
        table.HeaderRow();

        table.NextColumn();
        table.NextColumn();
        if (_sourceCombo.Draw("##newSource"u8, 0, Im.ContentRegion.Available.X, out var newSource, id => HideSource(id, 0),
                MountCombo.NewSourceLabel))
            _endAction = () => _manager.AddRule(newSource);
        table.DrawFrameColumn("选择原坐骑以添加新规则"u8);
        table.NextColumn();

        for (var i = 0; i < _manager.Rules.Count; ++i)
            DrawRow(table, i);

        _endAction?.Invoke();
        _endAction = null;
    }

    private void DrawRow(in Im.TableDisposable table, int index)
    {
        using var id   = Im.Id.Push(index);
        var       rule = _manager.Rules[index];

        table.NextColumn();
        var keyValid = _config.DeleteDesignModifier.IsActive();
        if (ImEx.Icon.Button(LunaStyle.DeleteIcon, "删除此规则。"u8, !keyValid))
            _endAction = () => _manager.DeleteRule(index);
        if (!keyValid)
            Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, $"按住 {_config.DeleteDesignModifier} 来删除此规则。");

        table.NextColumn();
        if (_sourceCombo.Draw("##source"u8, rule.Source, Im.ContentRegion.Available.X, out var newSource,
                id => HideSource(id, rule.Source)))
            _manager.ChangeSource(rule, newSource);

        table.NextColumn();
        if (_targetCombo.Draw("##target"u8, rule.Target, Im.ContentRegion.Available.X, out var newTarget,
                id => !MountModelState.ShowAsTarget(_manager.Mounts, rule.Source, id)))
            _manager.ChangeTarget(rule, newTarget);

        table.NextColumn();
        DrawEnabled(rule);
    }

    private void DrawEnabled(MountReplacementRule rule)
    {
        var warning = Warning(rule);
        using (ImStyleBorder.Frame.Push(new ColorParameter(Colors.SelectedRed), Im.Style.GlobalScale, warning.Length > 0))
        {
            var enabled = rule.Enabled;
            if (Im.Checkbox("##enabled"u8, ref enabled))
                _manager.SetRuleEnabled(rule, enabled);
        }

        if (warning.Length > 0)
            Im.Tooltip.OnHover(warning);
    }

    private bool HideSource(uint id, uint current)
        => id is 0
         || !(_manager.Mounts.TryGetValue(id, out var mount) && mount.Obtainable)
         || id != current && _manager.HasSource(id);

    private StringU8 Warning(MountReplacementRule rule)
    {
        if (!_manager.Mounts.TryGetValue(rule.Source, out var source))
            return StringU8.Empty;

        if (_manager.Mounts.TryGetValue(rule.Target, out var target))
        {
            if (source.Id == target.Id)
                return new StringU8("原坐骑与目标坐骑相同。"u8);

            if (MountModelState.CompatibilityIssue(source, target) is { } error)
                return new StringPair(error).Utf8;
        }

        if (source.ExtraSeats != 0)
            return new StringU8("只会将乘客位置挪过去，乘客动作仍然是原坐骑姿势。"u8);

        return StringU8.Empty;
    }
}
