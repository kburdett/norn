using Microsoft.UI.Xaml;

namespace WinUiCheck;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Tasks.ItemsSource = new System.Collections.ObjectModel.ObservableCollection<string> { "Pay water bill", "Patch Tuesday", "Location Test" };
    }

    public int ItemCount => Tasks.Items.Count;
}

