using System.Windows;
using MRF.Weighment.Desktop.ViewModels;

namespace MRF.Weighment.Desktop.Views;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
