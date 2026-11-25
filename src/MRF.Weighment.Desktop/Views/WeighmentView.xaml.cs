using System.Windows;

namespace MRF.Weighment.Desktop.Views;

public partial class WeighmentView : System.Windows.Controls.UserControl
{
    public WeighmentView()
    {
        InitializeComponent();

        // Always open at the top (entry form and live weight), even if a control deeper in the
        // page took focus while loading and scrolled itself into view.
        Loaded += (_, _) => Dispatcher.BeginInvoke(PageScroll.ScrollToTop, System.Windows.Threading.DispatcherPriority.ContextIdle);
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                Dispatcher.BeginInvoke(PageScroll.ScrollToTop, System.Windows.Threading.DispatcherPriority.ContextIdle);
            }
        };
    }
}
