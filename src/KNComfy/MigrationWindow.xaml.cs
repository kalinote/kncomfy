using System.Windows;
using System.Windows.Controls;

namespace KNComfy;

public partial class MigrationWindow : Window
{
    readonly List<MigrationEntry> items;
    public MigrationWindow(List<MigrationEntry> list, string from, string target)
    {
        InitializeComponent();
        Locations.Text = $"来源   {from}\n目标   {target}\\custom_nodes";
        Entries.ItemsSource = items = list;
        UpdateCount();
    }

    void UpdateCount()
    {
        var count = items.Count(i => i.Available && i.Chosen);
        var available = items.Count(i => i.Available);
        SelectAll.IsEnabled = available > 0;
        SelectAll.IsChecked = count > 0 && count == available;
        Summary.Text = $"已选 {count} / {available}   ·   跳过 {items.Count - available}";
        Confirm.IsEnabled = count > 0;
    }

    void All(object sender, RoutedEventArgs e)
    {
        foreach (var item in items) item.Chosen = item.Available && ((CheckBox)sender).IsChecked == true;
        Entries.Items.Refresh();
        UpdateCount();
    }

    void Changed(object sender, RoutedEventArgs e) => UpdateCount();
    void Accept(object sender, RoutedEventArgs e) => DialogResult = true;
}
