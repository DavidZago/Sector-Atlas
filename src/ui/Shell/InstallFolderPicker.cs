using System;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using Forms = System.Windows.Forms;

namespace DiskMap
{
    internal sealed class InstallFolderPicker : Window, Forms.IWin32Window
    {
        private readonly TextBox path;
        private readonly TextBlock hint;
        private readonly Button confirm;

        internal string SelectedFolder { get; private set; }
        IntPtr Forms.IWin32Window.Handle { get { return new WindowInteropHelper(this).Handle; } }

        internal InstallFolderPicker(Window owner, string suggestedFolder)
        {
            Title = "Map install folder";
            if (owner != null && owner.IsVisible) Owner = owner;
            WindowStartupLocation = Owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            MinWidth = 360;
            Width = Math.Min(535, SystemParameters.WorkArea.Width);
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;

            FrameworkElement layout;
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DiskMap.InstallFolderPicker.xaml"))
                layout = (FrameworkElement)XamlReader.Load(stream);
            Content = layout;
            path = (TextBox)layout.FindName("FolderPath");
            hint = (TextBlock)layout.FindName("FolderPathHint");
            confirm = (Button)layout.FindName("ConfirmInstallFolder");
            var browse = (Button)layout.FindName("BrowseInstallFolder");
            var ownerLayout = owner == null ? null : owner.Content as FrameworkElement;
            if (ownerLayout != null)
            {
                var style = ownerLayout.TryFindResource(typeof(Button)) as Style;
                confirm.Style = browse.Style = ((Button)layout.FindName("CancelInstallFolder")).Style = style;
            }
            path.Text = suggestedFolder ?? String.Empty;
            path.TextChanged += delegate { ValidatePath(); };
            browse.Click += delegate { Browse(); };
            confirm.Click += delegate {
                if (!confirm.IsEnabled) return;
                SelectedFolder = path.Text.Trim();
                DialogResult = true;
            };
            ValidatePath();
            Loaded += delegate { path.Focus(); path.SelectAll(); };
        }

        // Leave filesystem checks to the scanner. Typing a path should never open it.
        private void ValidatePath()
        {
            string text = path.Text.Trim();
            if (text.StartsWith(@"\\?\", StringComparison.Ordinal)) text = text.Substring(4);
            bool drive = text.Length >= 3 && ((text[0] >= 'A' && text[0] <= 'Z') || (text[0] >= 'a' && text[0] <= 'z')) &&
                text[1] == ':' && text[2] == '\\';
            confirm.IsEnabled = drive;
            hint.Text = drive ? "" : @"Enter a full local path, such as C:\Apps.";
        }

        private void Browse()
        {
            using (var browser = new Forms.FolderBrowserDialog())
            {
                browser.Description = "Choose the installation folder to map";
                browser.ShowNewFolderButton = false;
                if (confirm.IsEnabled) browser.SelectedPath = path.Text.Trim();
                if (browser.ShowDialog(this) == Forms.DialogResult.OK) path.Text = browser.SelectedPath;
            }
        }
    }
}
