using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using InputPlus.Core;
using InputPlus.Core.Qbar;
using InputPlus.Core.Settings;
using InputPlus.UI.Windows;

namespace InputPlus.UI.Controls;

/// <summary>树上一个节点是哪种东西。</summary>
public enum FavoriteNodeKind
{
    /// <summary>一级分组（条目的 <see cref="QEntry.Group"/>）。</summary>
    Group,

    /// <summary>二级目录（条目的 <see cref="QEntry.Dir2"/>）。</summary>
    Dir,

    /// <summary>一条收藏。</summary>
    Entry,
}

/// <summary>
/// 条目在树上的"长相"（图标 / 首字 / 首字底色）。
///
/// <para>
/// 为什么由外面传进来而不是这里自己算：这些值在设置页的平表里已经算过一遍了
/// （<c>EntryVm</c>：品牌图标、异步补图标、按关键字取稳定颜色）。这里再算一遍
/// 就是两份实现，而两份实现迟早会出现"表里有图标、树上没有"。
/// </para>
/// </summary>
public sealed record FavoriteNodeVisual(ImageSource? Icon, string Initial, Brush LetterBrush);

/// <summary>
/// 树上的一个节点。三种 Kind 共用一套属性，XAML 里按 <see cref="Kind"/> 用
/// <c>DataTrigger</c> 切换显示。
/// </summary>
public sealed class FavoriteNode : INotifyPropertyChanged
{
    private string _name;
    private bool _isSelected;
    private bool _isExpanded = true;
    private bool _dropBefore;
    private bool _dropAfter;
    private bool _dropInto;

    public FavoriteNode(FavoriteNodeKind kind, string name, string realGroup, string realDir)
    {
        NodeKind = kind;
        _name = name;
        RealGroup = realGroup ?? "";
        RealDir = realDir ?? "";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>节点类型（强类型，代码里用）。</summary>
    public FavoriteNodeKind NodeKind { get; }

    /// <summary>节点类型（给 XAML 的 <c>DataTrigger</c> 用：<c>group</c> / <c>dir</c> / <c>entry</c>）。</summary>
    public string Kind => NodeKind switch
    {
        FavoriteNodeKind.Group => "group",
        FavoriteNodeKind.Dir => "dir",
        _ => "entry",
    };

    /// <summary>条目节点对应的那条收藏；分组 / 目录节点是 null。</summary>
    public QEntry? Entry { get; init; }

    /// <summary>父节点（拖放时要找"同桶的下一条"，得靠它）。根节点为 null。</summary>
    public FavoriteNode? Parent { get; set; }

    /// <summary>子节点：分组 → 条目 + 目录，目录 → 条目。</summary>
    public ObservableCollection<FavoriteNode> Children { get; } = new();

    /// <summary>写回 <see cref="QEntry.Group"/> 的真实值（"" = 未分组）。</summary>
    public string RealGroup { get; }

    /// <summary>写回 <see cref="QEntry.Dir2"/> 的真实值（"" = 直接挂在一级下）。</summary>
    public string RealDir { get; }

    /// <summary>显示名：条目用关键字，分组 / 目录用原名。</summary>
    public string Name
    {
        get => _name;
        private set => Set(ref _name, value, nameof(Name));
    }

    /// <summary>右侧那行灰字：条目的备注 / 内容，组和目录的条目数。</summary>
    public string Note { get; private set; } = "";

    /// <summary>悬停提示（条目给"关键字 + 内容"，组给条目数）。</summary>
    public string Tooltip { get; private set; } = "";

    /// <summary>内容缺失（图片 / 富文本的 blob 文件被手删）。见 <see cref="FavoriteNote.IsMissing"/>。</summary>
    public bool Missing { get; private set; }

    /// <summary>图标（可能为 null，那时显示首字色块）。</summary>
    public ImageSource? Icon { get; init; }

    /// <summary>首字（图标缺失时显示）。</summary>
    public string Initial { get; init; } = "?";

    /// <summary>首字色块的底色。</summary>
    public Brush LetterBrush { get; init; } = Brushes.Transparent;

    /// <summary>有图标 → 显示图片。</summary>
    public Visibility HasIconVisibility =>
        Icon == null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>没图标 → 显示首字色块。</summary>
    public Visibility NoIconVisibility =>
        Icon == null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>选中状态（容器样式双向绑到 TreeViewItem.IsSelected）。</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value, nameof(IsSelected));
    }

    /// <summary>展开状态（默认展开：树的层级只有两层，收起来只会让人以为条目丢了）。</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set => Set(ref _isExpanded, value, nameof(IsExpanded));
    }

    /// <summary>拖放指示：落点在这一行的上面。</summary>
    public bool DropBefore
    {
        get => _dropBefore;
        set => Set(ref _dropBefore, value, nameof(DropBefore));
    }

    /// <summary>拖放指示：落点在这一行的下面。</summary>
    public bool DropAfter
    {
        get => _dropAfter;
        set => Set(ref _dropAfter, value, nameof(DropAfter));
    }

    /// <summary>拖放指示：落进这一行（组 / 目录被整行高亮）。</summary>
    public bool DropInto
    {
        get => _dropInto;
        set => Set(ref _dropInto, value, nameof(DropInto));
    }

    /// <summary>
    /// 「显示在附加菜单」勾选（只有条目节点有意义）。
    ///
    /// 平表里这是第 4 列；换成树之后这一列不能丢 —— 它是固定项**唯一**
    /// 能进附加菜单的入口。写回的是 <see cref="QEntry.ShowInMiddleMenu"/>，
    /// 写完抛 <see cref="MiddleMenuToggled"/> 让树去通知宿主保存。
    /// </summary>
    public bool ShowInMiddleMenu
    {
        get => Entry?.ShowInMiddleMenu == true;
        set
        {
            if (Entry == null || Entry.ShowInMiddleMenu == value) return;
            Entry.ShowInMiddleMenu = value;
            Raise(nameof(ShowInMiddleMenu));
            MiddleMenuToggled?.Invoke();
        }
    }

    /// <summary>勾选变了（树据此抛 <c>Changed</c>）。</summary>
    internal Action? MiddleMenuToggled { get; set; }

    /// <summary>条目被改名 / 改内容 / 备注被后台补上之后，把显示刷新一遍。</summary>
    public void Refresh()
    {
        if (Entry == null) return;
        Name = string.IsNullOrWhiteSpace(Entry.Key) ? Loc.T("（未命名）") : Entry.Key;
        Note = FavoriteNote.Of(Entry);
        Tooltip = FavoriteNote.Tooltip(Entry);
        bool missing = FavoriteNote.IsMissing(Entry);
        if (missing != Missing)
        {
            Missing = missing;
            Raise(nameof(Missing));
        }
        Raise(nameof(Note));
        Raise(nameof(Tooltip));
    }

    /// <summary>建节点时把显示文字一次算好（<see cref="Entry"/> 已由 init 设好）。</summary>
    internal void InitText()
    {
        if (Entry == null) return;
        Name = string.IsNullOrWhiteSpace(Entry.Key) ? Loc.T("（未命名）") : Entry.Key;
        Note = FavoriteNote.Of(Entry);
        Tooltip = FavoriteNote.Tooltip(Entry);
        Missing = FavoriteNote.IsMissing(Entry);
    }

    /// <summary>分组 / 目录节点的副标题（"3 项"）。</summary>
    internal void SetCount(int count)
    {
        Note = Loc.F("{0} 项", count);
        Tooltip = Note;
        Raise(nameof(Note));
        Raise(nameof(Tooltip));
    }

    private void Set<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Raise(name);
    }

    private void Raise(string name)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 固定项的两级树（T05）：一级组 → 二级目录 → 条目，全层可拖放。
///
/// <para>
/// <b>它改的是同一份 <see cref="QEntry"/> 列表</b>（宿主传进来的那个 List 引用），
/// 拖放只写 <see cref="QEntry.Group"/> / <c>Dir2</c> / <c>SortIndex</c> / <c>SortStamp"/>，
/// 然后抛 <see cref="Changed"/> 让宿主 <c>SaveSettings()</c>。
/// 于是"树上拖一下"和"右边改一个字"落的是同一条路径 —— 不会出现树上动了、文件没动。
/// </para>
///
/// <para>
/// <b>顺序</b>：桶内顺序由 <see cref="FavoriteOrder.ArrangeWithinBucket"/> 决定，
/// 没手动排过的桶保持传入顺序（= 与今天完全一致）。
/// </para>
///
/// <para>
/// <b>拖放语义</b>（都写进代码里，界面上只给一句提示）：
/// <list type="bullet">
///   <item>落在分组行上 → 进这个组的一级（<c>Dir2 = ""</c>）；</item>
///   <item>落在目录行上 → 进这个目录；</item>
///   <item>落在条目行上半 / 下半 → 插到它前面 / 后面（同桶）；</item>
///   <item>落在空白处 → 移出分组，回到「未分组」；这条**只在有分组时才有意义**，
///         没分组时落空白等于原地不动（重编号但顺序不变）。</item>
/// </list>
/// </para>
/// </summary>
public partial class FavoriteTree : UserControl
{
    /// <summary>拖放用的数据格式（同进程内传递，带上节点本身）。</summary>
    private const string DragFormat = "InputPlus.FavoriteNode";

    /// <summary>拖起来之前要挪过这么多像素 —— 否则"点一下选中"会被当成拖。</summary>
    private const double DragThreshold = 6;

    private IList<QEntry>? _all;
    private Func<QEntry, bool>? _keep;
    private Func<QEntry, FavoriteNodeVisual?>? _visualOf;

    private Point _pressPoint;
    private FavoriteNode? _pressNode;
    private bool _dragging;
    private bool _suppressSelection;
    private FavoriteNode? _hoverNode;
    private bool _hoverAfter;

    public FavoriteTree()
    {
        InitializeComponent();
        HintText.Text = Loc.T("拖到分组或目录上即可移动；拖到条目上下方调整顺序；拖到空白处移出分组。");
        UpdateButtons();
    }

    /// <summary>选中了某条收藏（分组 / 目录节点不触发）。宿主用它来切编辑区。</summary>
    public event Action<QEntry>? EntrySelected;

    /// <summary>树改动落到了条目上（拖放 / 新建分组 / 恢复排序）。宿主保存设置。</summary>
    public event Action? Changed;

    /// <summary>要给用户说一句话（清理结果）。宿主接到之后弹自己的提示条。</summary>
    public event Action<string>? Message;

    /// <summary>当前选中的条目；选的是分组 / 目录节点时为 null。</summary>
    public QEntry? SelectedEntry { get; private set; }

    /// <summary>新建条目该落进哪个一级组（真实值，"" = 未分组）。</summary>
    public string TargetGroup { get; private set; } = "";

    /// <summary>新建条目该落进哪个二级目录（真实值，"" = 一级下）。</summary>
    public string TargetDir { get; private set; } = "";

    /// <summary>
    /// 载入 / 重载整棵树。
    /// </summary>
    /// <param name="all">固定项列表本身（拖放会直接改里面的条目）。</param>
    /// <param name="keep">过滤谓词（过滤框的搜索结果）；null = 全留。</param>
    /// <param name="visualOf">条目图标 / 首字 / 底色的来源；null = 全用默认首字。</param>
    public void Load(IList<QEntry> all, Func<QEntry, bool>? keep = null,
        Func<QEntry, FavoriteNodeVisual?>? visualOf = null)
    {
        if (all == null) return;
        _all = all;
        _keep = keep;
        _visualOf = visualOf;
        Rebuild(null);
    }

    /// <summary>某一条被改名 / 改内容之后刷新显示（不重建树，保住选中与展开状态）。</summary>
    public void RefreshEntry(QEntry entry)
    {
        if (entry == null || Tree.ItemsSource == null) return;
        FavoriteNode? node = FindNode((IEnumerable<FavoriteNode>)Tree.ItemsSource, entry);
        node?.Refresh();
    }

    /// <summary>把某一条选中（新建之后要落到它身上）。</summary>
    public void SelectEntry(QEntry entry)
    {
        if (entry == null || Tree.ItemsSource == null) return;
        FavoriteNode? node = FindNode((IEnumerable<FavoriteNode>)Tree.ItemsSource, entry);
        if (node != null) node.IsSelected = true;
    }

    // ───────────────────────── 建树 ─────────────────────────

    private void Rebuild(QEntry? select)
    {
        if (_all == null) return;

        var roots = new List<FavoriteNode>();
        foreach (FavoriteGroup group in FavoriteGroups.Build(_all, _keep))
        {
            string realGroup = RealGroupName(group.Name);
            var groupNode = new FavoriteNode(FavoriteNodeKind.Group, group.Name, realGroup, "");
            foreach (QEntry entry in group.Entries)
            {
                FavoriteNode child = MakeEntryNode(entry, realGroup, "");
                groupNode.Children.Add(child);
            }
            foreach (FavoriteDir dir in group.Dirs)
            {
                var dirNode = new FavoriteNode(FavoriteNodeKind.Dir, dir.Name, realGroup, dir.Name);
                foreach (QEntry entry in dir.Entries)
                {
                    FavoriteNode child = MakeEntryNode(entry, realGroup, dir.Name);
                    dirNode.Children.Add(child);
                }
                dirNode.SetCount(dirNode.Children.Count);
                dirNode.Parent = groupNode;
                groupNode.Children.Add(dirNode);
            }
            groupNode.SetCount(FavoriteGroups.CountEntries(new[] { group }));
            roots.Add(groupNode);
        }

        _suppressSelection = true;
        Tree.ItemsSource = roots;

        /* 重建之后节点全是新对象，"刚才选中的那条"必须重新选一次：
           不选的话用户拖完会看到"编辑区还停在这条、树上谁都没选"。 */
        FavoriteNode? target = select == null ? null : FindNode(roots, select);
        if (target == null) target = roots.Count == 0 ? null : FirstEntryNode(roots[0]) ?? roots[0];
        if (target != null) target.IsSelected = true;
        _suppressSelection = false;

        if (target != null) ApplySelection(target);
        else
        {
            SelectedEntry = null;
            TargetGroup = "";
            TargetDir = "";
        }
        UpdateButtons();
    }

    private FavoriteNode MakeEntryNode(QEntry entry, string realGroup, string realDir)
    {
        FavoriteNodeVisual? visual = null;
        try { visual = _visualOf?.Invoke(entry); }
        catch (Exception ex) { CoreLog.Swallow(ex, "收藏树图标"); }

        var node = new FavoriteNode(FavoriteNodeKind.Entry,
            string.IsNullOrWhiteSpace(entry.Key) ? Loc.T("（未命名）") : entry.Key, realGroup, realDir)
        {
            Entry = entry,
            Icon = visual?.Icon,
            Initial = string.IsNullOrWhiteSpace(visual?.Initial) ? "?" : visual!.Initial,
            LetterBrush = visual?.LetterBrush ?? Brushes.Transparent,
        };
        node.InitText();
        /* 勾「附加菜单」直接落到条目的对象上（不需要重建树），
           但要立刻落盘 —— 勾完就关设置页是常态。 */
        node.MiddleMenuToggled = () => Changed?.Invoke();
        return node;
    }

    /// <summary>「未分组」这个名字是显示用的，写回设置时必须是空串（老配置里没有它）。</summary>
    private static string RealGroupName(string groupName)
        => string.Equals(groupName, FavoriteGroups.DefaultGroup, StringComparison.Ordinal) ? "" : groupName;

    private static FavoriteNode? FindNode(IEnumerable<FavoriteNode> nodes, QEntry entry)
    {
        foreach (FavoriteNode node in nodes)
        {
            if (node.Entry != null && ReferenceEquals(node.Entry, entry)) return node;
            FavoriteNode? hit = FindNode(node.Children, entry);
            if (hit != null) return hit;
        }
        return null;
    }

    private static FavoriteNode? FirstEntryNode(FavoriteNode node)
    {
        if (node.Entry != null) return node;
        foreach (FavoriteNode child in node.Children)
        {
            FavoriteNode? hit = FirstEntryNode(child);
            if (hit != null) return hit;
        }
        return null;
    }

    // ───────────────────────── 选中 ─────────────────────────

    private void OnTreeSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_suppressSelection) return;
        if (e.NewValue is not FavoriteNode node) return;
        ApplySelection(node);
        UpdateButtons();
    }

    private void ApplySelection(FavoriteNode node)
    {
        SelectedEntry = node.Entry;
        TargetGroup = node.RealGroup;
        TargetDir = node.RealDir;
        if (node.Entry != null) EntrySelected?.Invoke(node.Entry);
    }

    private void UpdateButtons()
    {
        bool hasEntry = SelectedEntry != null;
        if (NewGroupButton != null) NewGroupButton.IsEnabled = hasEntry;
        if (NewDirButton != null) NewDirButton.IsEnabled = hasEntry;
        /* 「恢复常用排序」只对"排过的桶"有用；没排过时按下去什么都不会变，
           但按钮不禁用 —— 用户点了没反应比按钮是灰的更难解释。这里不禁用，
           改成保留可用，语义="把这个桶恢复成按常用排序"。 */
        if (ResetOrderButton != null) ResetOrderButton.IsEnabled = hasEntry;
    }

    // ───────────────────────── 拖放 ─────────────────────────

    private void OnTreePressDown(object sender, MouseButtonEventArgs e)
    {
        _pressNode = NodeAt(e.OriginalSource as DependencyObject);
        _pressPoint = e.GetPosition(Tree);
        _dragging = false;
    }

    private void OnTreeMouseUp(object sender, MouseButtonEventArgs e)
    {
        _pressNode = null;
    }

    private void OnTreeLostCapture(object sender, MouseEventArgs e)
    {
        _pressNode = null;
    }

    private void OnTreeMouseMove(object sender, MouseEventArgs e)
    {
        if (_pressNode == null || _dragging) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _pressNode = null;
            return;
        }
        if (_pressNode.NodeKind != FavoriteNodeKind.Entry || _pressNode.Entry == null) return;

        Point p = e.GetPosition(Tree);
        if (Math.Abs(p.X - _pressPoint.X) < DragThreshold &&
            Math.Abs(p.Y - _pressPoint.Y) < DragThreshold) return;

        _dragging = true;
        try
        {
            var data = new DataObject(DragFormat, _pressNode);
            DragDrop.DoDragDrop(Tree, data, DragDropEffects.Move);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "收藏树拖拽");
        }
        finally
        {
            _dragging = false;
            _pressNode = null;
            ClearHover();
        }
    }

    private void OnTreeDragOver(object sender, DragEventArgs e)
    {
        FavoriteNode? dragged = e.Data.GetDataPresent(DragFormat)
            ? e.Data.GetData(DragFormat) as FavoriteNode
            : null;
        bool ok = dragged?.Entry != null;
        e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
        if (!ok)
        {
            ClearHover();
            return;
        }

        (FavoriteNode? node, bool after) = ResolveDrop(e);
        if (node != null && ReferenceEquals(node, dragged)) node = null;
        SetHover(node, after);
    }

    private void OnTreeDragLeave(object sender, DragEventArgs e) => ClearHover();

    private void OnTreeDrop(object sender, DragEventArgs e)
    {
        FavoriteNode? dragged = e.Data.GetDataPresent(DragFormat)
            ? e.Data.GetData(DragFormat) as FavoriteNode
            : null;
        QEntry? entry = dragged?.Entry;
        ClearHover();
        e.Handled = true;
        if (entry == null || _all == null) return;

        (FavoriteNode? target, bool after) = ResolveDrop(e);
        if (target != null && ReferenceEquals(target, dragged)) return;   // 拖到自己身上 = 不动

        string group;
        string dir;
        QEntry? before = null;

        if (target == null)
        {
            /* 空白处 = 移出分组。这里是有意为之：树上没有"外面"这个落点，
               而"把条目从组里拖出来"必须有地方可落，否则只能靠按钮。 */
            group = "";
            dir = "";
        }
        else if (target.NodeKind == FavoriteNodeKind.Group)
        {
            group = target.RealGroup;
            dir = "";
        }
        else if (target.NodeKind == FavoriteNodeKind.Dir)
        {
            group = target.RealGroup;
            dir = target.RealDir;
        }
        else
        {
            group = target.RealGroup;
            dir = target.RealDir;
            before = after ? NextEntry(target) : target.Entry;
        }

        MoveEntry(entry, group, dir, before);
    }

    /// <summary>落点解析：鼠标下面是哪个节点、落在上半还是下半。</summary>
    private (FavoriteNode? Node, bool After) ResolveDrop(DragEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        var item = source == null ? null : ItemsControl.ContainerFromElement(Tree, source) as TreeViewItem;
        if (item?.DataContext is not FavoriteNode node) return (null, false);
        double height = item.ActualHeight;
        bool after = height > 0 && e.GetPosition(item).Y > height / 2;
        return (node, after);
    }

    /// <summary>同一个桶里，紧跟在 <paramref name="node"/> 后面的那一条（没有 → null = 排到桶尾）。</summary>
    private static QEntry? NextEntry(FavoriteNode node)
    {
        if (node.Parent == null) return null;
        int at = node.Parent.Children.IndexOf(node);
        if (at < 0) return null;
        for (int i = at + 1; i < node.Parent.Children.Count; i++)
        {
            FavoriteNode sibling = node.Parent.Children[i];
            if (sibling.Entry != null) return sibling.Entry;
            /* 撞到二级目录就停：目录里的条目属于另一个桶，
               "插到它前面"跨桶之后索引就没有意义了。 */
            if (sibling.NodeKind == FavoriteNodeKind.Dir) return null;
        }
        return null;
    }

    private void MoveEntry(QEntry entry, string group, string dir2, QEntry? before)
    {
        if (_all == null) return;
        FavoriteOrder.Move(_all, entry, group, dir2, before);
        Rebuild(entry);
        Changed?.Invoke();
    }

    private void SetHover(FavoriteNode? node, bool after)
    {
        if (ReferenceEquals(node, _hoverNode) && after == _hoverAfter) return;
        ClearHover();
        _hoverNode = node;
        _hoverAfter = after;
        if (node == null) return;

        if (node.NodeKind == FavoriteNodeKind.Entry) node.DropAfter = after;
        else node.DropInto = true;
        if (node.NodeKind == FavoriteNodeKind.Entry && !after) node.DropBefore = true;
    }

    private void ClearHover()
    {
        if (_hoverNode != null)
        {
            _hoverNode.DropBefore = false;
            _hoverNode.DropAfter = false;
            _hoverNode.DropInto = false;
        }
        _hoverNode = null;
        _hoverAfter = false;
    }

    private FavoriteNode? NodeAt(DependencyObject? source)
    {
        if (source == null) return null;
        var item = ItemsControl.ContainerFromElement(Tree, source) as TreeViewItem;
        return item?.DataContext as FavoriteNode;
    }

    // ───────────────────────── 头部按钮 ─────────────────────────

    private void OnNewGroupClick(object sender, RoutedEventArgs e)
    {
        if (_all == null || SelectedEntry == null) return;
        Window? owner = Window.GetWindow(this);
        string? name = TextPromptWindow.Ask(owner,
            Loc.T("移到新分组"),
            Loc.T("输入分组名，例如：工作、项目、常用。同名分组会自动合并。"),
            "");
        if (name == null) return;
        name = name.Trim();
        if (name.Length == 0) return;
        MoveEntry(SelectedEntry, name, "", null);
    }

    private void OnNewDirClick(object sender, RoutedEventArgs e)
    {
        if (_all == null || SelectedEntry == null) return;
        Window? owner = Window.GetWindow(this);
        string group = TargetGroup;
        string hint = group.Length == 0
            ? Loc.T("输入目录名。这一条会移进「未分组」下的新目录。")
            : Loc.F("输入目录名。这一条会移进「{0}」下的新目录。", group);
        string? name = TextPromptWindow.Ask(owner, Loc.T("移到新目录"), hint, "");
        if (name == null) return;
        name = name.Trim();
        if (name.Length == 0) return;
        MoveEntry(SelectedEntry, group, name, null);
    }

    private void OnResetOrderClick(object sender, RoutedEventArgs e)
    {
        if (_all == null || SelectedEntry == null) return;
        string key = FavoriteGroups.BucketKey(SelectedEntry);
        FavoriteOrder.ClearManual(_all.Where(x =>
            x != null && string.Equals(FavoriteGroups.BucketKey(x), key, StringComparison.OrdinalIgnoreCase)));
        QEntry keep = SelectedEntry;
        Rebuild(keep);
        Changed?.Invoke();
    }

    /// <summary>
    /// 清理内容目录里没人引用的文件。<b>只有用户点这个按钮才会发生。</b>
    ///
    /// 传的是**完整的固定项列表**（<see cref="_all" />）—— 传一半就等于把另一半的图片删了。
    /// </summary>
    private void OnCleanupClick(object sender, RoutedEventArgs e)
    {
        if (_all == null) return;
        int removed = FavoriteStore.CleanupOrphans(_all);
        long left = FavoriteStore.TotalBytes(_all);
        string text = removed > 0
            ? Loc.F("已清理 {0} 个没有被引用的内容文件，现在占用 {1}。", removed, SizeText(left))
            : Loc.T("没有需要清理的内容文件。");
        Message?.Invoke(text);

        /* 清理可能把某几条变成"内容缺失"（如果配置里引用了一个本来就不存在的名字），
           刷新一遍让树上的显示跟上。 */
        Rebuild(SelectedEntry);
    }

    /// <summary>字节数给人看的一句话（和图片收藏对话框里那句同一套写法）。</summary>
    private static string SizeText(long bytes)
        => bytes >= 1024 * 1024
            ? Loc.F("{0} MB", Math.Round(bytes / 1048576.0, 1))
            : Loc.F("{0} KB", Math.Max(0, bytes / 1024));
}
