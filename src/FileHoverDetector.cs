using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;

namespace ShiftConvert
{
    internal sealed class HoverResult
    {
        public string[] Paths { get; set; }
        public bool IsDragging { get; set; }
        public string SourceKind { get; set; }
    }

    internal static class FileHoverDetector
    {
        private static readonly Guid SID_STopLevelBrowser = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");
        private static readonly Guid IID_IShellBrowser = new Guid("000214E2-0000-0000-C000-000000000046");

        [ComImport]
        [Guid("6d5140c1-7436-11ce-8034-00aa006009fa")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IServiceProviderCom
        {
            [PreserveSig]
            int QueryService(ref Guid guidService, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppvObject);
        }

        [ComImport]
        [Guid("00000114-0000-0000-C000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IOleWindowCom
        {
            [PreserveSig]
            int GetWindow(out IntPtr phwnd);

            [PreserveSig]
            int ContextSensitiveHelp(bool fEnterMode);
        }

        [ComImport]
        [Guid("000214E2-0000-0000-C000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellBrowserCom
        {
            [PreserveSig] int GetWindow(out IntPtr phwnd);
            [PreserveSig] int ContextSensitiveHelp(bool fEnterMode);
            [PreserveSig] int InsertMenusSB(IntPtr hmenuShared, IntPtr lpMenuWidths);
            [PreserveSig] int SetMenuSB(IntPtr hmenuShared, IntPtr holemenuRes, IntPtr hwndActiveObject);
            [PreserveSig] int RemoveMenusSB(IntPtr hmenuShared);
            [PreserveSig] int SetStatusTextSB([MarshalAs(UnmanagedType.LPWStr)] string pszStatusText);
            [PreserveSig] int EnableModelessSB(bool fEnable);
            [PreserveSig] int TranslateAcceleratorSB(IntPtr pmsg, ushort wID);
            [PreserveSig] int BrowseObject(IntPtr pidl, uint wFlags);
            [PreserveSig] int GetViewStateStream(uint grfMode, out IntPtr ppStrm);
            [PreserveSig] int GetControlWindow(uint id, out IntPtr lphwnd);
            [PreserveSig] int SendControlMsg(uint id, uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr pret);
            [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.IUnknown)] out object ppshv);
        }

        private static readonly HashSet<string> BlockedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".sys", ".msi", ".scr", ".com", ".cpl", ".msc"
        };

        public static HoverResult DetectAtCursor(NativeMethods.POINT pt)
        {
            bool lmbDown = NativeMethods.IsMouseLeftDown();
            bool dragImg = NativeMethods.IsDragImageActive();
            bool isDragging = lmbDown && dragImg;

            IntPtr hwnd = NativeMethods.WindowFromPoint(pt);
            IntPtr rootHwnd = hwnd != IntPtr.Zero ? NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT) : IntPtr.Zero;
            string rootClass = NativeMethods.GetWindowClass(rootHwnd);
            string localClass = NativeMethods.GetWindowClass(hwnd);

            // Also detect drag started from Explorer/Desktop even if drag image hasn't appeared yet
            if (lmbDown && !isDragging)
            {
                if (IsDesktopWindow(hwnd, rootHwnd, rootClass, localClass) ||
                    rootClass == "CabinetWClass" || rootClass == "ExploreWClass")
                {
                    isDragging = true;
                }
            }

            if (isDragging)
            {
                string[] dragged = TryGetSelectedFromShell(rootHwnd, rootClass);
                if (dragged != null && dragged.Length > 0)
                {
                    return new HoverResult { Paths = dragged, IsDragging = true, SourceKind = "drag" };
                }
                return new HoverResult { Paths = new string[0], IsDragging = true, SourceKind = "drag-drop" };
            }

            // 1. Desktop hover
            if (IsDesktopWindow(hwnd, rootHwnd, rootClass, localClass))
            {
                string file = TryDetectDesktopHover(pt);
                if (!string.IsNullOrEmpty(file))
                {
                    return new HoverResult { Paths = new[] { file }, IsDragging = false, SourceKind = "desktop" };
                }
            }

            // 2. File Explorer hover
            if (rootClass == "CabinetWClass" || rootClass == "ExploreWClass")
            {
                string file = TryDetectExplorerHover(pt, rootHwnd);
                if (!string.IsNullOrEmpty(file))
                {
                    return new HoverResult { Paths = new[] { file }, IsDragging = false, SourceKind = "explorer" };
                }
            }

            // 3. Common Open/Save File Dialog (#32770)
            if (rootClass == "#32770")
            {
                string file = TryDetectFileDialogHover(pt, rootHwnd);
                if (!string.IsNullOrEmpty(file))
                {
                    return new HoverResult { Paths = new[] { file }, IsDragging = false, SourceKind = "dialog" };
                }
            }

            // 4. Everything search (voidtools)
            if (rootClass == "EVERYTHING" || localClass == "EVERYTHING_LISTVIEW")
            {
                string file = TryDetectEverythingHover(pt);
                if (!string.IsNullOrEmpty(file))
                {
                    return new HoverResult { Paths = new[] { file }, IsDragging = false, SourceKind = "everything" };
                }
            }

            return null;
        }

        private static bool IsDesktopWindow(IntPtr hwnd, IntPtr rootHwnd, string rootClass, string localClass)
        {
            if (rootClass == "Progman" || rootClass == "WorkerW") return true;
            if (localClass == "SysListView32")
            {
                IntPtr p1 = NativeMethods.GetParent(hwnd);
                string c1 = NativeMethods.GetWindowClass(p1);
                if (c1 == "SHELLDLL_DefView")
                {
                    IntPtr p2 = NativeMethods.GetParent(p1);
                    string c2 = NativeMethods.GetWindowClass(p2);
                    if (c2 == "Progman" || c2 == "WorkerW") return true;
                }
            }
            return false;
        }

        private static AutomationElement FindListItemAtPoint(NativeMethods.POINT pt, out string itemTypeHint)
        {
            itemTypeHint = null;
            try
            {
                AutomationElement el = AutomationElement.FromPoint(new Point(pt.X, pt.Y));
                if (el == null) return null;

                TreeWalker walker = TreeWalker.ControlViewWalker;
                AutomationElement curr = el;
                for (int i = 0; i < 8 && curr != null; i++)
                {
                    ControlType ct = curr.Current.ControlType;
                    if (ct == ControlType.ListItem || ct == ControlType.DataItem)
                    {
                        string cls = curr.Current.ClassName ?? string.Empty;
                        // Avoid matching navigation-pane TreeItems or unrelated toolbar controls
                        if (cls.IndexOf("Tree", StringComparison.OrdinalIgnoreCase) >= 0) return null;
                        itemTypeHint = curr.Current.ItemType;
                        return curr;
                    }
                    if (ct == ControlType.TreeItem || ct == ControlType.MenuItem || ct == ControlType.Button)
                    {
                        return null;
                    }
                    curr = walker.GetParent(curr);
                }
            }
            catch { }
            return null;
        }

        private static string TryDetectDesktopHover(NativeMethods.POINT pt)
        {
            string typeHint;
            AutomationElement item = FindListItemAtPoint(pt, out typeHint);
            if (item == null) return null;

            string displayName = (item.Current.Name ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(displayName)) return null;

            string userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string commonDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);

            string resolved = MatchFileInDirectory(userDesktop, displayName, typeHint);
            if (resolved != null) return resolved;

            resolved = MatchFileInDirectory(commonDesktop, displayName, typeHint);
            if (resolved != null) return resolved;

            // Fallback via Shell.Application Desktop namespace
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                foreach (int ns in new[] { 0, 0x19 })
                {
                    dynamic folder = shell.NameSpace(ns);
                    if (folder == null) continue;
                    string hit = MatchShellFolderItems(folder, displayName, typeHint);
                    if (hit != null) return hit;
                }
            }
            catch { }

            return null;
        }

        private static string TryDetectExplorerHover(NativeMethods.POINT pt, IntPtr cabinetHwnd)
        {
            string typeHint;
            AutomationElement item = FindListItemAtPoint(pt, out typeHint);
            if (item == null) return null;

            string displayName = (item.Current.Name ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(displayName)) return null;

            // Also inspect child text elements in Details/Tiles view for Type hint if needed
            if (string.IsNullOrEmpty(typeHint))
            {
                typeHint = ExtractExplorerItemTypeChild(item);
            }

            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                dynamic windows = shell.Windows();
                int count = windows.Count;
                dynamic fallbackTab = null;

                for (int i = 0; i < count; i++)
                {
                    dynamic win = windows.Item(i);
                    if (win == null) continue;
                    long whwnd = 0;
                    try { whwnd = Convert.ToInt64(win.HWND); } catch { continue; }
                    if (new IntPtr(whwnd) != cabinetHwnd) continue;

                    if (fallbackTab == null) fallbackTab = win;
                    if (IsActiveShellTab(win))
                    {
                        string hit = ResolveFromShellWindow(win, displayName, typeHint);
                        if (hit != null) return hit;
                    }
                }

                if (fallbackTab != null)
                {
                    string hit = ResolveFromShellWindow(fallbackTab, displayName, typeHint);
                    if (hit != null) return hit;
                }
            }
            catch { }

            return null;
        }

        private static bool IsActiveShellTab(object shellWindow)
        {
            try
            {
                IServiceProviderCom sp = shellWindow as IServiceProviderCom;
                if (sp == null) return false;
                Guid sid = SID_STopLevelBrowser;
                Guid iid = IID_IShellBrowser;
                object browserObj;
                if (sp.QueryService(ref sid, ref iid, out browserObj) != 0 || browserObj == null) return false;
                IShellBrowserCom browser = browserObj as IShellBrowserCom;
                if (browser == null) return false;

                object viewObj;
                if (browser.QueryActiveShellView(out viewObj) == 0 && viewObj != null)
                {
                    IOleWindowCom oleWin = viewObj as IOleWindowCom;
                    IntPtr viewHwnd;
                    if (oleWin != null && oleWin.GetWindow(out viewHwnd) == 0 && viewHwnd != IntPtr.Zero)
                    {
                        return NativeMethods.IsWindowVisible(viewHwnd);
                    }
                }
                IntPtr tabHwnd;
                if (browser.GetWindow(out tabHwnd) == 0 && tabHwnd != IntPtr.Zero)
                {
                    return NativeMethods.IsWindowVisible(tabHwnd);
                }
            }
            catch { }
            return false;
        }

        private static string ResolveFromShellWindow(dynamic win, string displayName, string typeHint)
        {
            try
            {
                dynamic doc = win.Document;
                if (doc == null) return null;
                dynamic folder = doc.Folder;
                if (folder == null) return null;

                string folderPath = null;
                try { folderPath = Convert.ToString(folder.Self.Path); } catch { }

                if (!string.IsNullOrEmpty(folderPath) && Directory.Exists(folderPath))
                {
                    string fast = MatchFileInDirectory(folderPath, displayName, typeHint);
                    if (fast != null) return fast;
                }

                return MatchShellFolderItems(folder, displayName, typeHint);
            }
            catch { }
            return null;
        }

        private static string MatchShellFolderItems(dynamic folder, string displayName, string typeHint)
        {
            try
            {
                dynamic items = folder.Items();
                int count = items.Count;
                int limit = Math.Min(count, 1500);
                List<string> matches = new List<string>();

                for (int i = 0; i < limit; i++)
                {
                    dynamic it = items.Item(i);
                    if (it == null) continue;
                    string itName = Convert.ToString(it.Name);
                    string itPath = Convert.ToString(it.Path);
                    string baseNoExt = !string.IsNullOrEmpty(itPath) ? Path.GetFileNameWithoutExtension(itPath) : null;
                    string baseWithExt = !string.IsNullOrEmpty(itPath) ? Path.GetFileName(itPath) : null;
                    if (string.Equals(itName, displayName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(baseWithExt, displayName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(baseNoExt, displayName, StringComparison.OrdinalIgnoreCase))
                    {
                        bool isFolder = false;
                        try { isFolder = Convert.ToBoolean(it.IsFolder); } catch { }
                        if (isFolder) continue;

                        string resolved = NormalizeResolvedFile(itPath);
                        if (resolved != null)
                        {
                            if (!string.IsNullOrEmpty(typeHint))
                            {
                                try
                                {
                                    string detailType = Convert.ToString(folder.GetDetailsOf(it, 2));
                                    if (string.Equals(detailType, typeHint, StringComparison.OrdinalIgnoreCase))
                                    {
                                        return resolved;
                                    }
                                }
                                catch { }
                            }
                            matches.Add(resolved);
                        }
                    }
                }
                if (matches.Count > 0) return matches[0];
            }
            catch { }
            return null;
        }

        private static string MatchFileInDirectory(string dir, string displayName, string typeHint)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;

            // Exact match (when HideFileExt == 0 or extension included in displayName)
            string direct = Path.Combine(dir, displayName);
            string normDirect = NormalizeResolvedFile(direct);
            if (normDirect != null) return normDirect;

            // Shortcut exact match
            string directLnk = Path.Combine(dir, displayName + ".lnk");
            if (File.Exists(directLnk))
            {
                string target = ResolveShortcutTarget(directLnk);
                if (target != null) return target;
            }

            // Hidden extension match (when HideFileExt == 1)
            try
            {
                string[] candidates = Directory.GetFiles(dir, displayName + ".*");
                List<string> valid = new List<string>();
                foreach (string c in candidates)
                {
                    if (string.Equals(Path.GetFileNameWithoutExtension(c), displayName, StringComparison.OrdinalIgnoreCase))
                    {
                        string norm = NormalizeResolvedFile(c);
                        if (norm != null) valid.Add(norm);
                    }
                }
                if (valid.Count == 1) return valid[0];
                if (valid.Count > 1)
                {
                    if (!string.IsNullOrEmpty(typeHint))
                    {
                        string upperHint = typeHint.ToUpperInvariant();
                        foreach (string v in valid)
                        {
                            string ext = Path.GetExtension(v).TrimStart('.').ToUpperInvariant();
                            if (ext.Length > 0 && upperHint.Contains(ext)) return v;
                        }
                    }
                    return valid[0];
                }
            }
            catch { }

            return null;
        }

        private static string NormalizeResolvedFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                return ResolveShortcutTarget(path);
            }
            if (!File.Exists(path)) return null;
            string ext = Path.GetExtension(path);
            if (string.IsNullOrEmpty(ext) || BlockedTargets.Contains(ext)) return null;
            return path;
        }

        private static string ResolveShortcutTarget(string lnkPath)
        {
            try
            {
                dynamic wsh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                dynamic sc = wsh.CreateShortcut(lnkPath);
                string target = Convert.ToString(sc.TargetPath);
                if (string.IsNullOrEmpty(target) || !File.Exists(target)) return null;
                string ext = Path.GetExtension(target);
                if (string.IsNullOrEmpty(ext) || BlockedTargets.Contains(ext)) return null;
                return target;
            }
            catch
            {
                return null;
            }
        }

        private static string ExtractExplorerItemTypeChild(AutomationElement item)
        {
            try
            {
                System.Windows.Automation.Condition cond = new PropertyCondition(AutomationElement.AutomationIdProperty, "System.ItemTypeText");
                AutomationElement el = item.FindFirst(TreeScope.Children, cond);
                if (el != null) return el.Current.Name;
            }
            catch { }
            return null;
        }

        private static string TryDetectFileDialogHover(NativeMethods.POINT pt, IntPtr dialogHwnd)
        {
            string typeHint;
            AutomationElement item = FindListItemAtPoint(pt, out typeHint);
            if (item == null) return null;
            string displayName = (item.Current.Name ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(displayName)) return null;

            try
            {
                AutomationElement dlg = AutomationElement.FromHandle(dialogHwnd);
                if (dlg == null) return null;
                System.Windows.Automation.Condition tbCond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ToolBar);
                AutomationElementCollection toolbars = dlg.FindAll(TreeScope.Descendants, tbCond);
                foreach (AutomationElement tb in toolbars)
                {
                    string name = tb.Current.Name ?? string.Empty;
                    if (name.StartsWith("Address: ", StringComparison.OrdinalIgnoreCase))
                    {
                        string folder = name.Substring("Address: ".Length).Trim();
                        string hit = MatchFileInDirectory(folder, displayName, typeHint);
                        if (hit != null) return hit;
                    }
                }
            }
            catch { }
            return null;
        }

        private static string TryDetectEverythingHover(NativeMethods.POINT pt)
        {
            string typeHint;
            AutomationElement item = FindListItemAtPoint(pt, out typeHint);
            if (item == null) return null;

            try
            {
                string itemName = (item.Current.Name ?? string.Empty).Trim();
                AutomationElementCollection children = item.FindAll(TreeScope.Children, System.Windows.Automation.Condition.TrueCondition);
                List<string> texts = new List<string>();
                if (!string.IsNullOrEmpty(itemName)) texts.Add(itemName);
                foreach (AutomationElement c in children)
                {
                    string n = (c.Current.Name ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(n)) texts.Add(n);
                }

                string fileName = texts.Count > 0 ? texts[0] : null;
                foreach (string t in texts)
                {
                    if (t.Contains(":\\") && Directory.Exists(t) && !string.IsNullOrEmpty(fileName))
                    {
                        string candidate = NormalizeResolvedFile(Path.Combine(t, fileName));
                        if (candidate != null) return candidate;
                    }
                }
            }
            catch { }
            return null;
        }

        private static string[] TryGetSelectedFromShell(IntPtr rootHwnd, string rootClass)
        {
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                List<string> result = new List<string>();

                if (rootClass == "CabinetWClass" || rootClass == "ExploreWClass")
                {
                    dynamic windows = shell.Windows();
                    for (int i = 0; i < windows.Count; i++)
                    {
                        dynamic win = windows.Item(i);
                        long whwnd = 0;
                        try { whwnd = Convert.ToInt64(win.HWND); } catch { continue; }
                        if (new IntPtr(whwnd) != rootHwnd) continue;
                        if (!IsActiveShellTab(win)) continue;
                        CollectSelectedPaths(win, result);
                        break;
                    }
                }
                else
                {
                    // Desktop selected items via IShellWindows.FindWindowSW(SWC_DESKTOP = 8)
                    object empty1 = Type.Missing;
                    object empty2 = Type.Missing;
                    int hwndOut;
                    dynamic desktopWin = shell.Windows().FindWindowSW(ref empty1, ref empty2, 8, out hwndOut, 1);
                    if (desktopWin != null)
                    {
                        CollectSelectedPaths(desktopWin, result);
                    }
                }
                return result.ToArray();
            }
            catch
            {
                return new string[0];
            }
        }

        private static void CollectSelectedPaths(dynamic shellWin, List<string> result)
        {
            try
            {
                dynamic sel = shellWin.Document.SelectedItems();
                int count = sel.Count;
                for (int i = 0; i < count; i++)
                {
                    dynamic it = sel.Item(i);
                    bool isFolder = false;
                    try { isFolder = Convert.ToBoolean(it.IsFolder); } catch { }
                    if (isFolder) continue;
                    string norm = NormalizeResolvedFile(Convert.ToString(it.Path));
                    if (norm != null) result.Add(norm);
                }
            }
            catch { }
        }
    }
}
