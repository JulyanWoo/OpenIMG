using System.Windows;
using OpenIMG.App.ViewModels;

namespace OpenIMG.App.Views;

public partial class ReviewDialog : Window
{
    public ReviewDialog(ReviewViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.RequestClose += () => Close();
    }
}
