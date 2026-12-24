using Glamourer.Gui;
using ImSharp;
using Luna;

namespace Glamourer.MountReplacement.Gui;

public sealed class MountCombo(MountReplacementManager manager, string firstLabel)
    : FilterComboBase<MountCombo.MountCacheItem>(new MountFilter(), ConfigData.Default with { DirtyCacheOnClose = true })
{
    public const string UnsetLabel     = "请选择";
    public const string NewSourceLabel = "在此处选择坐骑";

    private uint                                        _current;
    private Func<uint, bool>?                           _hide;
    private readonly Dictionary<ImGuiId, HashSet<uint>> _openFavorites = [];

    public readonly struct MountCacheItem(uint id, string name, string filter, string suffix, bool header)
    {
        public readonly uint       Id       = id;
        public readonly StringPair Name     = new(name);
        public readonly string     Filter   = filter;
        public readonly StringPair Suffix   = new(suffix);
        public readonly bool       IsHeader = header;
    }

    private sealed class MountFilter : TextFilterBase<MountCacheItem>
    {
        protected override string ToFilterString(in MountCacheItem item, int globalIndex)
            => item.Filter;
    }

    public string ToDisplayName(uint id)
        => id is 0 ? firstLabel : manager.Mounts.TryGetValue(id, out var mount) ? ToDisplayName(mount) : $"未知坐骑 (#{id})";

    private static string ToDisplayName(MountInfo mount)
        => $"{mount.Name} (#{mount.Id})";

    protected override IEnumerable<MountCacheItem> GetItems()
    {
        if (_hide?.Invoke(0) is not true)
            yield return new MountCacheItem(0, firstLabel, firstLabel, string.Empty, false);

        if (!_openFavorites.TryGetValue(CurrentId, out var favorites))
            _openFavorites[CurrentId] = favorites = [..manager.Favorites];

        var visible = new List<MountInfo>();
        foreach (var mount in manager.Mounts.Values)
        {
            if (_hide?.Invoke(mount.Id) is true)
                continue;

            visible.Add(mount);
        }

        var groups = visible.GroupBy(MountSyncGroup.From)
            .OrderBy(group => group.Key.ExtraSeats)
            .ThenByDescending(group => group.Key.IsFlying)
            .ToArray();

        foreach (var group in groups)
        {
            var label = group.Key.Title();
            var rows  = group
                .OrderByDescending(mount => favorites.Contains(mount.Id))
                .ThenBy(mount => mount.Name, StringComparer.OrdinalIgnoreCase)
                .Select(mount => (mount, Name: ToDisplayName(mount), Type: MountSyncGroup.TypeLabel(mount)))
                .ToArray();
            if (label is not null)
            {
                var names = string.Join('\n', rows.Select(row => $"{row.Name}\n{row.Type}"));
                yield return new MountCacheItem(0, label, $"{label}\n{names}", string.Empty, true);
            }

            foreach (var row in rows)
                yield return new MountCacheItem(row.mount.Id, row.Name, $"{label}\n{row.Type}\n{row.Name}", row.Type, false);
        }
    }

    protected override float ItemHeight
        => Im.Style.TextHeightWithSpacing;

    protected override bool DrawItem(in MountCacheItem item, int globalIndex, bool selected)
    {
        if (item.IsHeader)
        {
            using var disabled = Im.Enabled(false);
            Im.Selectable(item.Name.Utf8, false);
            return false;
        }

        if (item.Id != 0 && DrawFavorite(item.Id))
            return false;

        if (item.Id != 0)
            Im.Line.Same();
        var chosen = Im.Selectable(item.Name.Utf8, selected);
        if (!item.Suffix.IsEmpty)
        {
            Im.Line.Same();
            using (ImGuiColor.Text.Push(ImGuiColor.TextDisabled.Get()))
                ImEx.TextRightAligned(item.Suffix.Utf8);
        }

        return chosen;
    }

    private bool DrawFavorite(uint id)
    {
        var favorite = manager.IsFavorite(id);
        var hovering = Im.Mouse.IsHoveringRectangle(Rectangle.FromSize(Im.Cursor.ScreenPosition, new Vector2(Im.Style.TextHeight)));
        ImEx.Icon.Draw(LunaStyle.FavoriteIcon,
            hovering ? ColorId.FavoriteStarHovered.Value : favorite ? ColorId.FavoriteStarOn.Value : ColorId.FavoriteStarOff.Value);
        if (!Im.Item.Clicked())
            return false;

        manager.ToggleFavorite(id);
        return true;
    }

    public bool Draw(Utf8StringHandler<LabelStringHandlerBuffer> label, uint current, float width, out uint newId,
        Func<uint, bool>? hide = null, string? preview = null)
    {
        _current = current;
        _hide    = hide;
        try
        {
            if (!base.Draw(label, preview ?? ToDisplayName(current), StringU8.Empty, width, out var item) || item.IsHeader)
            {
                newId = current;
                return false;
            }

            newId = item.Id;
            return true;
        }
        finally
        {
            _hide = null;
        }
    }

    protected override bool HandleComboPopup(float width, ImGuiId id, ImSharp.Rectangle boundingBox, ImSharp.ComboFlags flags, out bool exit,
        out MountCacheItem ret)
    {
        if (!Im.Popup.IsOpen(id))
            _openFavorites.Remove(CurrentId);

        return base.HandleComboPopup(width, id, boundingBox, flags, out exit, out ret);
    }

    protected override bool IsSelected(MountCacheItem item, int globalIndex)
        => !item.IsHeader && item.Id == _current;

    protected override FilterComboBaseCache<MountCacheItem> CreateCache()
        => new Cache(this);

    private sealed class Cache(MountCombo parent) : FilterComboBaseCache<MountCacheItem>(parent)
    {
        public override bool HandleMouseWheel(int delta, out int newIndex)
        {
            newIndex = -1;
            if (delta is 0)
                return false;

            var index     = CurrentFilteredSelectionIndex;
            var direction = -Math.Sign(delta);
            for (var step = 0; step < Math.Abs(delta); ++step)
            {
                var next = NextSelectable(index, direction);
                if (next < 0)
                    break;

                index = next;
            }

            if (index < 0 || index == CurrentFilteredSelectionIndex)
                return false;

            CurrentFilteredSelectionIndex = index;
            newIndex = CurrentGlobalSelectionIndex = FilteredItems[index];
            return true;
        }

        protected override bool DrawKeyboardNavigation(out int selectedGlobalIndex)
        {
            Im.GetIo().CaptureTextInput = true;
            if (Im.Keyboard.IsPressed(Key.DownArrow))
                Move(1);
            else if (Im.Keyboard.IsPressed(Key.UpArrow))
                Move(-1);

            ClosePopup = Im.Keyboard.IsPressed(Key.Escape);
            if (!Im.Keyboard.IsPressed(Key.Enter))
            {
                selectedGlobalIndex = -1;
                return false;
            }

            ClosePopup = true;
            parent.EnterPressed();
            var index = CurrentFilteredSelectionIndex >= 0 ? CurrentFilteredSelectionIndex : NextSelectable(-1, 1);
            if (index >= 0)
            {
                selectedGlobalIndex = FilteredItems[index];
                return true;
            }

            ClosePopup          = false;
            selectedGlobalIndex = -1;
            return false;
        }

        private void Move(int direction)
        {
            var index = NextSelectable(CurrentFilteredSelectionIndex, direction);
            if (index < 0)
                return;

            CurrentFilteredSelectionIndex = index;
            CurrentGlobalSelectionIndex   = FilteredItems[index];
            SetScroll                     = true;
        }

        private int NextSelectable(int index, int direction)
        {
            if (FilteredItems.Count == 0 || direction == 0)
                return -1;

            for (var step = 0; step < FilteredItems.Count; ++step)
            {
                index = direction > 0
                    ? (index + 1) % FilteredItems.Count
                    : index < 0
                        ? FilteredItems.Count - 1
                        : (index - 1 + FilteredItems.Count) % FilteredItems.Count;
                if (!IsHeader(FilteredItems[index]))
                    return index;
            }

            return -1;
        }

        private bool IsHeader(int globalIndex)
            => (uint)globalIndex < (uint)UnfilteredItems.Count && UnfilteredItems[globalIndex].IsHeader;
    }
}
