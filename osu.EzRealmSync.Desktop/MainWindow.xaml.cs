using System.ComponentModel;
using osu.EzRealmSync.AppModel;
using osu.EzRealmSync.AppModel.Localization;
using osu.EzRealmSync.Desktop.Services;
using osu.EzRealmSync.Desktop.ViewModels;
using osu.Game.EzRealmSync;
using osu.Game.EzRealmSync.Models;

namespace osu.EzRealmSync.Desktop
{
    public partial class MainWindow
    {
        private ShellViewModel? vm;
        private WorkspacePageProvider? pageProvider;
        private string? lastSnackbarStatus;
        private bool suppressLanguageChange;
        private bool suppressNavChange;
        private int settingsPopupOpenDropdownCount;

        public MainWindow()
        {
            InitializeComponent();
            ApplicationThemeManager.Apply(this);
            DesktopTheme.Attach(this);
            Loaded += onLoaded;
        }

        private void onLoaded(object sender, RoutedEventArgs e)
        {
            wireContentDialogHitTest();
            wireSettingsPopupComboBoxes();
            WpfUiServices.Attach(RootContentDialogHost, RootSnackbarPresenter);

            if (DataContext is not ShellViewModel shell)
                return;

            vm = shell;
            pageProvider = new WorkspacePageProvider();
            pageProvider.Attach(shell);
            WorkspaceNav.SetPageProviderService(pageProvider);

            wireViewModel(shell);
            refreshChrome();
            refreshSettingsFlyout();
            navigateToTab(MainWorkspaceTab.Import);

            Loc.LanguageChanged += () => Dispatcher.Invoke(() =>
            {
                refreshChrome();
                refreshSettingsFlyout();
            });
        }

        private void wireContentDialogHitTest()
        {
            void syncHitTest() => RootContentDialogHost.IsHitTestVisible = RootContentDialogHost.Content != null;

            RootContentDialogHost.IsHitTestVisible = false;
            DependencyPropertyDescriptor
                .FromProperty(ContentProperty, typeof(ContentControl))
                .AddValueChanged(RootContentDialogHost, (_, _) => syncHitTest());
            syncHitTest();
        }

        /// <summary>
        /// ComboBox dropdowns are separate popups; keep the settings flyout open while any is expanded.
        /// </summary>
        private void wireSettingsPopupComboBoxes()
        {
            foreach (System.Windows.Controls.ComboBox combo in new[] { DatasetCombo, ErrorInjectionCombo })
            {
                combo.DropDownOpened += (_, _) =>
                {
                    settingsPopupOpenDropdownCount++;
                    SettingsPopup.StaysOpen = true;
                };
                combo.DropDownClosed += (_, _) =>
                {
                    settingsPopupOpenDropdownCount = Math.Max(0, settingsPopupOpenDropdownCount - 1);
                    if (settingsPopupOpenDropdownCount == 0)
                        SettingsPopup.StaysOpen = false;
                };
            }
        }

        private void wireViewModel(ShellViewModel shell)
        {
            shell.PropertyChanged += (_, e) =>
            {
                Dispatcher.Invoke(() =>
                {
                    switch (e.PropertyName)
                    {
                        case nameof(ShellViewModel.WindowTitle):
                            Title = shell.WindowTitle;
                            MainTitleBar.Title = shell.WindowTitle;
                            break;
                        case nameof(ShellViewModel.StatusMessage):
                            updateStatus(shell.StatusMessage);
                            break;
                        case nameof(ShellViewModel.Progress):
                            updateStatusProgressRing();
                            break;
                        case nameof(ShellViewModel.CurrentTab):
                            navigateToTab(shell.CurrentTab);
                            break;
                        case nameof(ShellViewModel.IsBusy):
                            UiTestModeSwitch.IsEnabled = !shell.IsBusy;
                            ConfirmDeleteSwitch.IsEnabled = !shell.IsBusy;
                            updateStatusProgressRing();
                            if (!shell.IsBusy)
                                lastSnackbarStatus = null;
                            break;
                        case nameof(ShellViewModel.ConfirmBeforeDelete):
                            ConfirmDeleteSwitch.IsChecked = shell.ConfirmBeforeDelete;
                            break;
                        case nameof(ShellViewModel.DarkTheme):
                            DarkThemeSwitch.IsChecked = shell.DarkTheme;
                            DesktopTheme.Apply(shell.DarkTheme);
                            break;
                        case nameof(ShellViewModel.CanUseFixAndExport):
                            updateFixExportNavEnabled();
                            break;
                    }
                });
            };

            shell.Presenter.UiTestMode.BindValueChanged(_ => Dispatcher.Invoke(() => UiTestModeSwitch.IsChecked = shell.Presenter.UiTestMode.Value));
            shell.Presenter.WorkspaceCapabilitiesChanged += () => Dispatcher.Invoke(updateFixExportNavEnabled);
            updateFixExportNavEnabled();
        }

        private void updateFixExportNavEnabled()
        {
            if (vm == null)
                return;

            bool enabled = vm.CanUseFixAndExport;
            NavFix.IsEnabled = enabled;
            NavExport.IsEnabled = enabled;
        }

        private void WorkspaceNav_OnSelectionChanged(object sender, RoutedEventArgs e)
        {
            if (suppressNavChange || vm == null)
                return;

            if (WorkspaceNav.SelectedItem is NavigationViewItem { TargetPageType: { } pageType })
                vm.CurrentTab = WorkspacePageProvider.TabForPageType(pageType);
        }

        private void navigateToTab(MainWorkspaceTab tab)
        {
            suppressNavChange = true;
            WorkspaceNav.Navigate(WorkspacePageProvider.PageTypeForTab(tab));
            suppressNavChange = false;
        }

        private void refreshChrome()
        {
            if (vm == null)
                return;

            Title = vm.WindowTitle;
            MainTitleBar.Title = vm.WindowTitle;
            NavImport.Content = Loc.Get("TabImport");
            NavData.Content = Loc.Get("TabData");
            NavSync.Content = Loc.Get("TabSync");
            NavFix.Content = Loc.Get("TabFix");
            NavExport.Content = Loc.Get("TabExport");
            updateFixExportNavEnabled();
            refreshLanguageCombo();
            updateStatus(vm.StatusMessage);
            updateStatusProgressRing();
            UiTestModeSwitch.IsEnabled = !vm.IsBusy;
        }

        private void updateStatusProgressRing()
        {
            if (vm == null)
                return;

            bool busy = vm.IsBusy;
            StatusProgressRing.Progress = busy ? vm.Progress : 0;
            StatusProgressRing.IsIndeterminate = busy && vm.Progress <= 0;
        }

        private void refreshLanguageCombo()
        {
            suppressLanguageChange = true;

            LanguageLabel.Text = Loc.Get("Language");
            LanguageCombo.Items.Clear();
            LanguageCombo.Items.Add(new ComboBoxItem { Content = Loc.Get("LanguageZh"), Tag = AppLanguage.ZhHans });
            LanguageCombo.Items.Add(new ComboBoxItem { Content = Loc.Get("LanguageEn"), Tag = AppLanguage.En });
            LanguageCombo.SelectedIndex = Loc.CurrentLanguage == AppLanguage.En ? 1 : 0;

            suppressLanguageChange = false;
        }

        private void refreshSettingsFlyout()
        {
            if (vm == null)
                return;

            SettingsButton.Content = Loc.Get("Settings");
            GeneralSettingsExpander.Header = Loc.Get("SettingsGeneral");
            UiTestModeSwitch.Content = Loc.Get("UiTestMode");
            UiTestHint.Text = Loc.Get("UiTestModeHint");
            UiTestModeSwitch.IsChecked = vm.Presenter.UiTestMode.Value;
            UiTestModeSwitch.IsEnabled = !vm.IsBusy;

            ConfirmDeleteSwitch.Content = Loc.Get("ConfirmBeforeDelete");
            ConfirmDeleteHint.Text = Loc.Get("ConfirmBeforeDeleteHint");
            ConfirmDeleteSwitch.IsChecked = vm.ConfirmBeforeDelete;
            ConfirmDeleteSwitch.IsEnabled = !vm.IsBusy;

            DarkThemeSwitch.Content = Loc.Get("DarkTheme");
            DarkThemeHint.Text = Loc.Get("DarkThemeHint");
            DarkThemeSwitch.IsChecked = vm.DarkTheme;

            bool showMock = vm.Presenter.UiTestMode.Value && vm.Presenter.MockService != null;
            MockSettingsExpander.Visibility = showMock ? Visibility.Visible : Visibility.Collapsed;

            if (!showMock || vm.Presenter.MockService == null)
                return;

            MockSettingsExpander.Header = Loc.Get("MockOptions");
            DatasetLabel.Text = Loc.Get("MockDataset");
            ErrorInjectionLabel.Text = Loc.Get("MockErrorInjection");

            DatasetCombo.Items.Clear();
            foreach (MockDatasetSize size in Enum.GetValues<MockDatasetSize>())
                DatasetCombo.Items.Add(new ComboBoxItem { Content = size.ToString(), Tag = size });

            ErrorInjectionCombo.Items.Clear();
            foreach (MockErrorInjection injection in Enum.GetValues<MockErrorInjection>())
                ErrorInjectionCombo.Items.Add(new ComboBoxItem { Content = injection.ToString(), Tag = injection });

            DatasetCombo.SelectedItem = findComboItem(DatasetCombo, vm.Presenter.MockService.Options.DatasetSize);
            ErrorInjectionCombo.SelectedItem = findComboItem(ErrorInjectionCombo, vm.Presenter.MockService.Options.ErrorInjection);
        }

        private static ComboBoxItem? findComboItem(System.Windows.Controls.ComboBox combo, object value)
        {
            foreach (object? item in combo.Items)
            {
                if (item is ComboBoxItem { Tag: var tag } boxItem && tag.Equals(value))
                    return boxItem;
            }

            return null;
        }

        private void LanguageCombo_OnChanged(object sender, SelectionChangedEventArgs e)
        {
            if (suppressLanguageChange)
                return;

            if (LanguageCombo.SelectedItem is ComboBoxItem { Tag: AppLanguage language })
                Loc.SetLanguage(language);
        }

        private void SettingsButton_OnClick(object sender, RoutedEventArgs e)
        {
            if (SettingsPopup.IsOpen)
            {
                SettingsPopup.IsOpen = false;
                return;
            }

            settingsPopupOpenDropdownCount = 0;
            SettingsPopup.StaysOpen = false;
            SettingsPopup.IsOpen = true;
            refreshSettingsFlyout();
        }

        private void UiTestModeSwitch_OnClick(object sender, RoutedEventArgs e)
        {
            if (vm == null)
                return;

            bool enabled = UiTestModeSwitch.IsChecked == true;
            if (vm.Presenter.UiTestMode.Value == enabled)
                return;

            vm.Presenter.UiTestMode.Value = enabled;
            refreshSettingsFlyout();
        }

        private void DarkThemeSwitch_OnClick(object sender, RoutedEventArgs e)
        {
            if (vm == null)
                return;

            vm.DarkTheme = DarkThemeSwitch.IsChecked == true;
        }

        private void ConfirmDeleteSwitch_OnClick(object sender, RoutedEventArgs e)
        {
            if (vm == null)
                return;

            vm.ConfirmBeforeDelete = ConfirmDeleteSwitch.IsChecked == true;
        }

        private void DatasetCombo_OnChanged(object sender, SelectionChangedEventArgs e)
        {
            if (vm?.Presenter.MockService != null && DatasetCombo.SelectedItem is ComboBoxItem { Tag: MockDatasetSize size })
                vm.Presenter.MockService.Options.DatasetSize = size;
        }

        private void ErrorInjectionCombo_OnChanged(object sender, SelectionChangedEventArgs e)
        {
            if (vm?.Presenter.MockService != null && ErrorInjectionCombo.SelectedItem is ComboBoxItem { Tag: MockErrorInjection injection })
                vm.Presenter.MockService.Options.ErrorInjection = injection;
        }

        private void updateStatus(string message)
        {
            StatusText.Text = message;

            if (string.IsNullOrWhiteSpace(message))
            {
                StatusText.ToolTip = null;
                StatusScrollViewer.Cursor = null;
            }
            else
            {
                StatusText.ToolTip = message + Environment.NewLine + Loc.Get("StatusClickToCopyHint");
                StatusScrollViewer.Cursor = Cursors.Hand;
            }

            if (vm == null || vm.IsBusy || string.IsNullOrWhiteSpace(message) || message == lastSnackbarStatus || isTransientStatus(message))
                return;

            lastSnackbarStatus = message;
            WpfUiSnackbar.Show(vm.WindowTitle, message, ControlAppearance.Info);
        }

        private void StatusScrollViewer_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(StatusText.Text))
                return;

            try
            {
                Clipboard.SetText(StatusText.Text);
                WpfUiSnackbar.Show(vm?.WindowTitle ?? Loc.Get("AppTitle"), Loc.Get("StatusCopiedToClipboard"), ControlAppearance.Success);
            }
            catch (Exception ex)
            {
                EzRealmSyncLog.Exception(ex, "Clipboard copy failed");
            }
        }

        private static bool isTransientStatus(string message) => message.Contains("扫描", StringComparison.Ordinal) ||
                                                                 message.Contains("Scanning", StringComparison.OrdinalIgnoreCase) ||
                                                                 message.Contains("计算", StringComparison.Ordinal) ||
                                                                 message.Contains("Computing", StringComparison.OrdinalIgnoreCase);
    }
}
