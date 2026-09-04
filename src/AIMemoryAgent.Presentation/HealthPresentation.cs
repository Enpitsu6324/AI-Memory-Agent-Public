using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using AIMemoryAgent.Access;

namespace AIMemoryAgent.Presentation;

public sealed record HealthPanelDiff(int Created, int Removed, int Moved, int ChangedProperties)
{
    public bool IsEmpty => Created == 0 && Removed == 0 && Moved == 0 && ChangedProperties == 0;
}

public sealed class HealthComponentPresentationItem : INotifyPropertyChanged
{
    private string _name;
    private string _status;
    private string _explanation;
    private string _technicalCode;
    private string _glyph;

    public HealthComponentPresentationItem(ProductHealthComponent component)
    {
        Key = component.Key;
        _name = component.NameZhCn;
        _status = component.StatusZhCn;
        _explanation = component.ExplanationZhCn;
        _technicalCode = TechnicalCodeFor(component);
        _glyph = GlyphFor(component.Level);
    }

    public string Key { get; }
    public string Name { get => _name; private set => SetProperty(ref _name, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Explanation { get => _explanation; private set => SetProperty(ref _explanation, value); }
    public string TechnicalCode { get => _technicalCode; private set => SetProperty(ref _technicalCode, value); }
    public string Glyph { get => _glyph; private set => SetProperty(ref _glyph, value); }

    public event PropertyChangedEventHandler? PropertyChanged;

    public int Update(ProductHealthComponent component)
    {
        if (!string.Equals(Key, component.Key, StringComparison.Ordinal))
            throw new InvalidOperationException("A health component identity cannot be changed.");

        var changed = 0;
        changed += UpdateField(ref _name, component.NameZhCn, nameof(Name));
        changed += UpdateField(ref _status, component.StatusZhCn, nameof(Status));
        changed += UpdateField(ref _explanation, component.ExplanationZhCn, nameof(Explanation));
        changed += UpdateField(ref _technicalCode, TechnicalCodeFor(component), nameof(TechnicalCode));
        changed += UpdateField(ref _glyph, GlyphFor(component.Level), nameof(Glyph));
        return changed;
    }

    private void SetProperty(ref string field, string value, [CallerMemberName] string? propertyName = null) =>
        _ = UpdateField(ref field, value, propertyName!);

    private int UpdateField(ref string field, string value, string propertyName)
    {
        if (string.Equals(field, value, StringComparison.Ordinal)) return 0;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return 1;
    }

    private static string TechnicalCodeFor(ProductHealthComponent component) =>
        component.ErrorCode is null ? "" : $"技术代码：{component.ErrorCode}";

    private static string GlyphFor(ProductHealthLevel level) => level == ProductHealthLevel.Green ? "✓" : "!";
}

public sealed class HealthPanelPresentation
{
    public ObservableCollection<HealthComponentPresentationItem> Items { get; } = new();
    public long CardCreations { get; private set; }
    public long CollectionMutations { get; private set; }
    public long PropertyNotifications { get; private set; }

    public HealthPanelDiff Apply(ProductHealthReport report)
    {
        var keys = report.Components.Select(component => component.Key).ToHashSet(StringComparer.Ordinal);
        var removed = 0;
        for (var index = Items.Count - 1; index >= 0; index--)
        {
            if (keys.Contains(Items[index].Key)) continue;
            Items.RemoveAt(index);
            removed++;
        }

        var created = 0;
        var moved = 0;
        var changedProperties = 0;
        for (var targetIndex = 0; targetIndex < report.Components.Count; targetIndex++)
        {
            var component = report.Components[targetIndex];
            var currentIndex = IndexOf(component.Key);
            HealthComponentPresentationItem item;
            if (currentIndex < 0)
            {
                item = new HealthComponentPresentationItem(component);
                Items.Insert(targetIndex, item);
                created++;
            }
            else
            {
                item = Items[currentIndex];
                if (currentIndex != targetIndex)
                {
                    Items.Move(currentIndex, targetIndex);
                    moved++;
                }
                changedProperties += item.Update(component);
            }
        }

        CardCreations += created;
        CollectionMutations += created + removed + moved;
        PropertyNotifications += changedProperties;
        return new HealthPanelDiff(created, removed, moved, changedProperties);
    }

    private int IndexOf(string key)
    {
        for (var index = 0; index < Items.Count; index++)
            if (string.Equals(Items[index].Key, key, StringComparison.Ordinal)) return index;
        return -1;
    }
}
