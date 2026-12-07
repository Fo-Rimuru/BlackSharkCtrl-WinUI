using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace BlackShark
{
    /// <summary>
    /// 自定义下拉：Button + MenuFlyout。
    /// 用来替代 WinUI ComboBox —— 后者放在 ScrollViewer 里时下拉弹层定位会错乱
    /// （实测三个 ComboBox 展开位置各不相同，有的甚至盖住自身）。
    /// 暴露 Options / SelectedIndex / SelectionChanged，用法与 ComboBox 基本一致。
    /// </summary>
    public sealed class OptionDropdown : Button
    {
        readonly List<string> _options = new List<string>();
        int _selectedIndex = -1;

        public OptionDropdown()
        {
            HorizontalAlignment = HorizontalAlignment.Stretch;
            HorizontalContentAlignment = HorizontalAlignment.Left;
            VerticalAlignment = VerticalAlignment.Center;
            Height = 36;
            FontSize = 13;
            Padding = new Thickness(12, 0, 12, 0);
            CornerRadius = new CornerRadius(6);
            Click += delegate { ShowMenu(); };
        }

        public IList<string> Options => _options;

        public int SelectedIndex
        {
            get { return _selectedIndex; }
            set
            {
                _selectedIndex = value;
                Content = value >= 0 && value < _options.Count ? _options[value] : "";
                EventHandler h = SelectionChanged;
                if (h != null) h(this, EventArgs.Empty);
            }
        }

        public event EventHandler SelectionChanged;

        void ShowMenu()
        {
            if (_options.Count == 0) return;
            MenuFlyout flyout = new MenuFlyout { Placement = FlyoutPlacementMode.Bottom };
            double minWidth = Math.Max(140, ActualWidth);
            for (int i = 0; i < _options.Count; i++)
            {
                int idx = i;
                MenuFlyoutItem item = new MenuFlyoutItem
                {
                    Text = _options[i],
                    MinWidth = minWidth
                };
                if (i == _selectedIndex) item.Icon = new FontIcon { Glyph = "\uE73E" };
                item.Click += delegate { SelectedIndex = idx; };
                flyout.Items.Add(item);
            }
            flyout.ShowAt(this);
        }
    }
}
