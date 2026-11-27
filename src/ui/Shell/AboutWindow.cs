using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;

namespace DiskMap
{
    internal sealed class AboutWindow : Window
    {
        internal AboutWindow(Window parent)
        {
            Title = "About Sector Atlas";
            if (parent != null && parent.IsVisible) Owner = parent;
            WindowStartupLocation = Owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            Width = Math.Min(580, SystemParameters.WorkArea.Width);
            Height = Math.Min(480, SystemParameters.WorkArea.Height);

            var assembly = typeof(AboutWindow).Assembly;
            FrameworkElement layout;
            using (var stream = assembly.GetManifestResourceStream("DiskMap.AboutWindow.xaml"))
                layout = (FrameworkElement)XamlReader.Load(stream);
            Content = layout;
            using (var notice = new StreamReader(assembly.GetManifestResourceStream("DiskMap.ProjectNotice")))
                ((TextBlock)layout.FindName("ProjectNotice")).Text = notice.ReadToEnd().TrimEnd();
            using (var license = new StreamReader(assembly.GetManifestResourceStream("DiskMap.License")))
                ((TextBox)layout.FindName("LicenseTerms")).Text = license.ReadToEnd();
        }
    }
}
