using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

public sealed record SparseSelectionResult(bool IsFullCheckout, IReadOnlyList<string> SelectedPaths);

/// <summary>
/// TortoiseSVN-style "Choose Items" modal repository browser for multi-level Sparse Checkout.
/// Displays a single root URL node with lazy-loaded nested folders & files, compact 19px rows,
/// 3-state checkboxes, and a bottom URL + item-count status bar next to OK / Cancel.
/// </summary>
public sealed class SparseItemsPickerWindow : Window
{
    public sealed class SparseTreeNode : INotifyPropertyChanged
    {
        private bool? _isChecked;
        private bool _isExpanded;

        public required string Name { get; init; }
        public required string RelativePath { get; init; }
        public required string FullUrl { get; init; }
        public required bool IsDirectory { get; init; }
        public bool IsRoot { get; init; }
        public bool IsPlaceholder { get; init; }
        public SparseTreeNode? Parent { get; init; }
        public ObservableCollection<SparseTreeNode> Children { get; } = [];

        public bool IsLoaded { get; set; }
        public bool IsLoading { get; set; }

        public bool? IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked != value)
                {
                    _isChecked = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded != value)
                {
                    _isExpanded = value;
                    OnPropertyChanged();
                }
            }
        }

        public string DisplayLabel => IsPlaceholder
            ? Name
            : IsDirectory ? $"📁 {Name}" : $"📄 {Name}";

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    private readonly string _repoUrl;
    private readonly string _revision;
    private readonly HashSet<string> _initialSelected;
    private readonly ObservableCollection<SparseTreeNode> _rootNodes = [];
    private readonly TreeView _treeView;
    private readonly TextBlock _selectedUrlLabel;
    private readonly TextBlock _countStatusLabel;
    private SparseTreeNode? _rootNode;
    private bool _suppressCheckEvents;

    public SparseItemsPickerWindow(
        string repoUrl,
        string revision = "HEAD",
        IReadOnlyList<string>? initialSelectedPaths = null)
    {
        _repoUrl = repoUrl.TrimEnd('/');
        _revision = string.IsNullOrWhiteSpace(revision) ? "HEAD" : revision.Trim();
        _initialSelected = initialSelectedPaths is { Count: > 0 }
            ? new HashSet<string>(initialSelectedPaths.Select(p => p.Trim('/')), StringComparer.OrdinalIgnoreCase)
            : [];

        Title = "- 版本库浏览器 - CrossSVN";
        Width = 680;
        Height = 510;
        MinWidth = 480;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _selectedUrlLabel = new TextBlock
        {
            Text = _repoUrl,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        _countStatusLabel = new TextBlock
        {
            Text = "正在读取远端目录...",
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        _treeView = new TreeView
        {
            ItemsSource = _rootNodes,
            ItemTemplate = new FuncTreeDataTemplate<SparseTreeNode>(
                (node, _) => BuildNodeVisual(node),
                node => node.Children)
        };
        _treeView.SelectionChanged += (_, _) =>
        {
            if (_treeView.SelectedItem is SparseTreeNode sel && !sel.IsPlaceholder && !string.IsNullOrEmpty(sel.FullUrl))
            {
                _selectedUrlLabel.Text = sel.FullUrl;
                UpdateBottomCounts(sel.IsDirectory ? sel : sel.Parent ?? _rootNode);
            }
        };

        var okBtn = UiKit.MakePrimaryButton("确定(O)", (_, _) => ConfirmAndClose());
        okBtn.MinWidth = 82;
        var cancelBtn = UiKit.MakeButton("取消", (_, _) => Close(null));
        cancelBtn.MinWidth = 82;

        var bottomBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 8, 0, 0),
            Children =
            {
                new StackPanel
                {
                    Spacing = 1,
                    Margin = new Thickness(0, 0, 12, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { _selectedUrlLabel, _countStatusLabel }
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Spacing = 8,
                    Children = { okBtn, cancelBtn },
                    [Grid.ColumnProperty] = 1
                }
            }
        };

        var root = new DockPanel { Margin = new Thickness(8), LastChildFill = true };
        DockPanel.SetDock(bottomBar, Dock.Bottom);
        root.Children.Add(bottomBar);
        root.Children.Add(UiKit.MakeSectionBorder(_treeView));
        Content = root;

        Opened += async (_, _) => await InitializeRootAsync();
    }

    private Control BuildNodeVisual(SparseTreeNode? node)
    {
        if (node is null) return new Panel();
        if (node.IsPlaceholder)
        {
            return new TextBlock
            {
                Text = node.Name,
                Opacity = 0.65,
                FontStyle = FontStyle.Italic,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        var cb = new CheckBox
        {
            IsThreeState = node.IsDirectory && !node.IsRoot,
            IsChecked = node.IsChecked,
            MinHeight = 16,
            MinWidth = 16,
            Padding = new Thickness(3, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        PropertyChangedEventHandler propHandler = (_, args) =>
        {
            if (args.PropertyName == nameof(SparseTreeNode.IsChecked))
                cb.IsChecked = node.IsChecked;
        };

        TreeViewItem? hookedTvi = null;
        EventHandler<AvaloniaPropertyChangedEventArgs>? expandHandler = null;

        cb.AttachedToVisualTree += (_, _) =>
        {
            cb.IsChecked = node.IsChecked;
            node.PropertyChanged -= propHandler;
            node.PropertyChanged += propHandler;

            if (node.IsDirectory)
            {
                Visual? cur = cb;
                while (cur is not null && cur is not TreeViewItem)
                    cur = cur.Parent as Visual;

                if (cur is TreeViewItem tvi)
                {
                    if (hookedTvi is not null && expandHandler is not null)
                        hookedTvi.PropertyChanged -= expandHandler;

                    hookedTvi = tvi;
                    if (node.IsRoot && !tvi.IsExpanded)
                        tvi.IsExpanded = true;

                    expandHandler = async (_, e) =>
                    {
                        if (e.Property == TreeViewItem.IsExpandedProperty && tvi.IsExpanded && !node.IsLoaded && !node.IsLoading)
                        {
                            await LoadChildrenAsync(node);
                        }
                    };
                    tvi.PropertyChanged += expandHandler;
                }
            }
        };
        cb.DetachedFromVisualTree += (_, _) =>
        {
            node.PropertyChanged -= propHandler;
            if (hookedTvi is not null && expandHandler is not null)
                hookedTvi.PropertyChanged -= expandHandler;
            hookedTvi = null;
        };

        cb.Click += (_, _) =>
        {
            if (_suppressCheckEvents) return;
            OnNodeCheckClicked(node);
        };

        var label = new TextBlock
        {
            Text = node.DisplayLabel,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var panel = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(cb, Dock.Left);
        panel.Children.Add(cb);
        panel.Children.Add(label);
        return panel;
    }

    private async Task InitializeRootAsync()
    {
        _rootNodes.Clear();
        _rootNode = new SparseTreeNode
        {
            Name = _repoUrl,
            RelativePath = string.Empty,
            FullUrl = _repoUrl,
            IsDirectory = true,
            IsRoot = true,
            IsChecked = true, // Matches TortoiseSVN: root is checked as base WC, children start unchecked for easy picking
            IsExpanded = true
        };
        _rootNodes.Add(_rootNode);
        _treeView.SelectedItem = _rootNode;

        await LoadChildrenAsync(_rootNode);
    }

    private async Task LoadChildrenAsync(SparseTreeNode parent)
    {
        if (parent.IsLoaded || parent.IsLoading || !parent.IsDirectory) return;
        parent.IsLoading = true;
        try
        {
            _countStatusLabel.Text = $"正在读取 {(parent.IsRoot ? "根目录" : parent.RelativePath)} ...";
            var entries = await AppRuntime.Instance.Svn.ListRemoteAsync(parent.FullUrl, _revision);
            parent.Children.Clear();

            bool hasInitialFilter = _initialSelected.Count > 0;
            foreach (var entry in entries.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                var name = entry.Name.Trim('/');
                var rel = parent.IsRoot ? name : $"{parent.RelativePath}/{name}";

                bool? childState;
                if (parent.IsRoot)
                {
                    // TortoiseSVN behavior: children under root start unchecked (unless previously selected)
                    childState = hasInitialFilter
                        ? DetermineInitialCheckState(rel, entry.IsDirectory)
                        : false;
                }
                else
                {
                    childState = parent.IsChecked switch
                    {
                        true => true,
                        false => false,
                        null => hasInitialFilter ? DetermineInitialCheckState(rel, entry.IsDirectory) : false
                    };
                }

                parent.Children.Add(CreateNode(entry, rel, parent, childState));
            }

            parent.IsLoaded = true;
            if (!parent.IsRoot)
                UpdateAncestors(parent);

            UpdateBottomCounts(parent);
        }
        catch (Exception ex)
        {
            parent.Children.Clear();
            parent.Children.Add(new SparseTreeNode
            {
                Name = $"(加载失败: {ex.Message})",
                RelativePath = string.Empty,
                FullUrl = string.Empty,
                IsDirectory = false,
                IsPlaceholder = true
            });
            _countStatusLabel.Text = "读取远端目录失败";
        }
        finally
        {
            parent.IsLoading = false;
        }
    }

    private SparseTreeNode CreateNode(SvnRepoEntry entry, string relPath, SparseTreeNode? parent, bool? isChecked)
    {
        var baseUrl = parent?.FullUrl ?? _repoUrl;
        var name = entry.Name.Trim('/');
        var fullUrl = !string.IsNullOrWhiteSpace(entry.FullUrl)
            ? entry.FullUrl.TrimEnd('/')
            : $"{baseUrl}/{Uri.EscapeDataString(name)}";

        var node = new SparseTreeNode
        {
            Name = name,
            RelativePath = relPath,
            FullUrl = fullUrl,
            IsDirectory = entry.IsDirectory,
            Parent = parent,
            IsChecked = isChecked
        };

        if (entry.IsDirectory)
        {
            node.Children.Add(new SparseTreeNode
            {
                Name = "正在加载...",
                RelativePath = string.Empty,
                FullUrl = string.Empty,
                IsDirectory = false,
                IsPlaceholder = true,
                Parent = node
            });
        }

        return node;
    }

    private bool? DetermineInitialCheckState(string relPath, bool isDir)
    {
        if (_initialSelected.Contains(relPath))
            return true;

        if (isDir)
        {
            var prefix = relPath + "/";
            if (_initialSelected.Any(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                return null;
        }

        return false;
    }

    private void OnNodeCheckClicked(SparseTreeNode node)
    {
        _suppressCheckEvents = true;
        try
        {
            if (node.IsRoot)
            {
                // Clicking root toggles all loaded children on/off (if any child is unchecked -> check all; else uncheck all)
                var realChildren = node.Children.Where(c => !c.IsPlaceholder).ToList();
                bool checkAll = realChildren.Any(c => c.IsChecked != true);
                node.IsChecked = true;
                foreach (var child in realChildren)
                    ApplyDownward(child, checkAll);
            }
            else
            {
                bool next = node.IsChecked != true;
                ApplyDownward(node, next);
                UpdateAncestors(node.Parent);
            }
        }
        finally
        {
            _suppressCheckEvents = false;
        }
        UpdateBottomCounts(_treeView.SelectedItem as SparseTreeNode ?? _rootNode);
    }

    private static void ApplyDownward(SparseTreeNode node, bool isChecked)
    {
        node.IsChecked = isChecked;
        if (!node.IsLoaded) return;
        foreach (var child in node.Children)
        {
            if (!child.IsPlaceholder)
                ApplyDownward(child, isChecked);
        }
    }

    private static void UpdateAncestors(SparseTreeNode? parent)
    {
        while (parent is not null)
        {
            if (parent.IsRoot)
            {
                // Root always stays checked as the base working copy container (like TortoiseSVN)
                parent.IsChecked = true;
                break;
            }

            var realChildren = parent.Children.Where(c => !c.IsPlaceholder).ToList();
            if (realChildren.Count > 0)
            {
                if (realChildren.All(c => c.IsChecked == true))
                    parent.IsChecked = true;
                else if (realChildren.All(c => c.IsChecked == false))
                    parent.IsChecked = false;
                else
                    parent.IsChecked = null;
            }
            parent = parent.Parent;
        }
    }

    public static List<string> CollectMinimalSelectedPaths(IEnumerable<SparseTreeNode> nodes)
    {
        var result = new List<string>();
        CollectRecursive(nodes, result);
        return result;
    }

    private static void CollectRecursive(IEnumerable<SparseTreeNode> nodes, List<string> result)
    {
        foreach (var node in nodes)
        {
            if (node.IsPlaceholder) continue;
            if (node.IsRoot)
            {
                CollectRecursive(node.Children, result);
                continue;
            }

            if (node.IsChecked == true)
            {
                result.Add(node.RelativePath);
            }
            else if (node.IsChecked is null && node.IsDirectory && node.IsLoaded)
            {
                CollectRecursive(node.Children, result);
            }
        }
    }

    private void UpdateBottomCounts(SparseTreeNode? activeDir)
    {
        var dir = activeDir is { IsDirectory: true, IsLoaded: true } ? activeDir : _rootNode;
        if (dir is null || !dir.IsLoaded) return;

        var items = dir.Children.Where(c => !c.IsPlaceholder).ToList();
        int files = items.Count(c => !c.IsDirectory);
        int folders = items.Count(c => c.IsDirectory);
        int picked = _rootNode is not null ? CollectMinimalSelectedPaths(_rootNode.Children).Count : 0;

        _countStatusLabel.Text = picked > 0
            ? $"已勾选 {picked} 项 · 已显示 {files} 个文件和 {folders} 文件夹，总共 {items.Count} 项。"
            : $"已显示 {files} 个文件和 {folders} 文件夹，总共 {items.Count} 项。";
    }

    private void ConfirmAndClose()
    {
        if (_rootNode is null)
        {
            Close(null);
            return;
        }

        var topChildren = _rootNode.Children.Where(c => !c.IsPlaceholder).ToList();
        if (topChildren.Count > 0 && topChildren.All(c => c.IsChecked == true))
        {
            Close(new SparseSelectionResult(IsFullCheckout: true, SelectedPaths: Array.Empty<string>()));
            return;
        }

        var selected = CollectMinimalSelectedPaths(topChildren);
        Close(new SparseSelectionResult(IsFullCheckout: false, SelectedPaths: selected));
    }
}
