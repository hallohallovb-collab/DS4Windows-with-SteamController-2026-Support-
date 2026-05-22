/*
DS4Windows
Copyright (C) 2023  Travis Nickles

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using DS4WinWPF.DS4Forms.ViewModels;
using DS4Windows;

namespace DS4WinWPF.DS4Forms
{
    /// <summary>
    /// Interaction logic for ControllerRegisterOptions.xaml
    /// </summary>
    public partial class ControllerRegisterOptionsWindow : Window
    {
        private ControllerRegDeviceOptsViewModel deviceOptsVM;

        public ControllerRegisterOptionsWindow(ControlServiceDeviceOptions deviceOptions, ControlService service)
        {
            InitializeComponent();

            deviceOptsVM = new ControllerRegDeviceOptsViewModel(deviceOptions, service);

            devOptionsDockPanel.DataContext = deviceOptsVM;
            deviceOptsVM.ControllerSelectedIndexChanged += ChangeActiveDeviceTab;
        }

        private void ChangeActiveDeviceTab(object sender, EventArgs e)
        {
            TabItem currentTab = deviceSettingsTabControl.SelectedItem as TabItem;
            if (currentTab != null)
            {
                currentTab.DataContext = null;
            }

            int tabIdx = deviceOptsVM.FindTabOptionsIndex();
            if (tabIdx >= 0)
            {
                TabItem pendingTab = deviceSettingsTabControl.Items[tabIdx] as TabItem;
                deviceOptsVM.FindFittingDataContext();
                pendingTab.DataContext = deviceOptsVM.DataContextObject;
            }

            deviceOptsVM.CurrentTabSelectedIndex = tabIdx;
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            deviceOptsVM.SaveControllerConfigs();

            devOptionsDockPanel.DataContext = null;
        }

        // ----------------------------------------------------------------
        // Steam Controller calibration / reset buttons. All forward to the
        // currently-selected SteamControllerDevice (if any). The wrapper
        // currently exposed in deviceSettingsTabControl already restricted
        // visibility, so we can safely look up the device by slot index.
        // ----------------------------------------------------------------
        private DS4Windows.InputDevices.SteamControllerDevice GetCurrentSteamDevice()
        {
            try
            {
                if (deviceOptsVM == null) return null;
                int idx = deviceOptsVM.ControllerSelectedIndex;
                if (idx < 0) return null;
                var item = deviceOptsVM.CurrentInputDevices[idx];
                return item?.Device as DS4Windows.InputDevices.SteamControllerDevice;
            }
            catch { return null; }
        }

        private void RunOnSteam(Action<DS4Windows.InputDevices.SteamControllerDevice> work, string label)
        {
            var dev = GetCurrentSteamDevice();
            if (dev == null)
            {
                MessageBox.Show(this,
                    "No Steam Controller is currently selected / connected in this slot.",
                    label, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            try { work(dev); }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"{label} failed: {ex.Message}",
                    label, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void CalibrateGyroBtn_Click(object sender, RoutedEventArgs e)     => RunOnSteam(d => d.CalibrateGyro(),     "Calibrate Gyro");
        private void CalibrateJoystickBtn_Click(object sender, RoutedEventArgs e) => RunOnSteam(d => d.CalibrateJoystick(), "Calibrate Joystick");
        private void CalibrateTriggersBtn_Click(object sender, RoutedEventArgs e) => RunOnSteam(d => d.CalibrateAnalogTriggers(), "Calibrate Triggers");
        private void ResetImuBtn_Click(object sender, RoutedEventArgs e)          => RunOnSteam(d => d.ResetIMU(),          "Reset IMU");
        private void LoadDefaultsBtn_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show(this,
                "Reset all controller settings to firmware defaults? Profile mappings are untouched.",
                "Load firmware defaults", MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK)
            {
                RunOnSteam(d => d.LoadDefaultSettings(), "Load firmware defaults");
            }
        }
        private void TurnOffBtn_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show(this,
                "Power off the controller? You'll need to press a button to wake it again.",
                "Turn off controller", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
            {
                RunOnSteam(d => d.TurnOffController(), "Turn off controller");
            }
        }
        private void FactoryResetBtn_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show(this,
                "FACTORY RESET will wipe all on-device settings, calibrations and digital mappings. Are you sure?",
                "Factory reset", MessageBoxButton.OKCancel, MessageBoxImage.Stop) == MessageBoxResult.OK)
            {
                RunOnSteam(d => d.FactoryReset(), "Factory reset");
            }
        }

        // Puts the wireless dongle into pairing mode. Wired controllers
        // silently no-op; the firmware ignores the command if not connected
        // via the Puck dongle.
        private void EnterPairingBtn_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show(this,
                "Put the wireless dongle into pairing mode? Press the dongle's physical pairing button within 30 seconds.",
                "Enter pairing mode", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
            RunOnSteam(d => d.EnterPairingMode(), "Enter pairing mode");
        }

        // Resets the Steam-Controller-specific section of the current profile
        // back to defaults — profile bindings untouched. Doesn't touch the
        // firmware (use Load firmware defaults for that).
        private void ResetSteamCtrlBtn_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show(this,
                "Reset all Steam-Controller-specific profile settings (trackpad modes, sensitivity, click pressures, haptic, gestures) to defaults? Profile bindings are untouched.",
                "Reset Steam Controller section", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;

            // Reach into the device's options store (which is the per-profile
            // SteamControllerOptions instance) and reset.
            var dev = GetCurrentSteamDevice();
            var opts = dev?.NativeOptionsStore;
            if (opts == null)
            {
                MessageBox.Show(this,
                    "No Steam Controller is currently selected / connected in this slot.",
                    "Reset Steam Controller section", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            opts.ResetToDefaults();

            // Push the reset values back to the live device so changes are
            // immediate (click pressures, haptic gain).
            try { dev.ApplyDeviceSettings(); } catch { /* logged elsewhere */ }
        }
    }
}
