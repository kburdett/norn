using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Norn.App.ViewModels;

namespace Norn.App;

/// <summary>Picks the task row or a header's template.</summary>
public sealed partial class TaskRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? TaskTemplate { get; set; }

    public DataTemplate? HeaderTemplate { get; set; }

    public DataTemplate? DateHeaderTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item switch
    {
        CompletedHeaderRow => HeaderTemplate,
        DateHeaderRow => DateHeaderTemplate,
        _ => TaskTemplate,
    };

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}
