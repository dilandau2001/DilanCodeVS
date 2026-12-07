using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using DilanCodeVS.Core.Prompts;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace DilanCodeVS
{
    /// <summary>
    /// What is selected in Test Explorer, with the last result of each node. Test Explorer does not publish it: its
    /// window's view model implements the public ITestWindowViewModel (SelectedNodes), whose nodes implement ITestNode
    /// and ITestNodeRunDetails (Outcome, TestFailedCount, DurationInMs). They are found by name and read by reflection;
    /// when that fails, the selection is unknown (null) and the actions use the failing tests of Test Explorer.
    /// </summary>
    internal static class TestExplorerSelection
    {
        private static WeakReference<object> _viewModel;

        /// <summary>The selected nodes (empty when nothing is selected), or null when Test Explorer is not open or cannot be read.</summary>
        public static List<SelectedTestNode> Read()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var viewModel = ViewModel();
                if (viewModel == null) return null;
                if (!(Property(viewModel, "ITestWindowViewModel", "SelectedNodes") is IEnumerable nodes)) return new List<SelectedTestNode>();
                var result = new List<SelectedTestNode>();
                foreach (var node in nodes)
                {
                    if (node == null) continue;
                    var isTest = Property(node, "ITestNode", "IsTest") is bool test && test;
                    var outcome = Property(node, "ITestNodeRunDetails", "Outcome")?.ToString();
                    var failedCount = Property(node, "ITestNodeRunDetails", "TestFailedCount") is int count ? count : 0;
                    result.Add(new SelectedTestNode
                    {
                        Name = Property(node, "ITestNode", "FullyQualifiedName") as string ?? "",
                        IsTest = isTest,
                        Project = Property(node, "ITestNode", "ProjectName") as string ?? "",
                        Failed = outcome == "Failed" || failedCount > 0,
                        DurationMs = Property(node, "ITestNodeRunDetails", "DurationInMs") is long duration ? duration : 0,
                    });
                }
                return result;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                System.Diagnostics.Debug.WriteLine("[Dilan] Test Explorer selection: " + ex.Message);
                return null;
            }
        }

        /// <summary>The view model of the active Test Explorer window, or of the first open one.</summary>
        private static object ViewModel()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            // The menu belongs to the active window: a Test Explorer there wins (there can be several).
            if (Package.GetGlobalService(typeof(SVsShellMonitorSelection)) is IVsMonitorSelection selection
                && ErrorHandler.Succeeded(selection.GetCurrentElementValue((uint)VSConstants.VSSELELEMID.SEID_WindowFrame, out var active))
                && active is IVsWindowFrame activeFrame && Remember(Of(activeFrame)) is object current)
                return current;
            if (_viewModel != null && _viewModel.TryGetTarget(out var cached)) return cached;

            if (Package.GetGlobalService(typeof(SVsUIShell)) is IVsUIShell shell && ErrorHandler.Succeeded(shell.GetToolWindowEnum(out var all)))
            {
                var one = new IVsWindowFrame[1];
                while (all.Next(1, one, out var fetched) == VSConstants.S_OK && fetched == 1)
                    if (Remember(Of(one[0])) is object found) return found;
            }
            return null;
        }

        private static object Remember(object viewModel)
        {
            if (viewModel != null) _viewModel = new WeakReference<object>(viewModel);
            return viewModel;
        }

        /// <summary>The Test Explorer view model of a tool window, or null if it is another window.</summary>
        private static object Of(IVsWindowFrame frame)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (ErrorHandler.Failed(frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out var view)) || view == null) return null;
            // Only the windows of Test Explorer are searched (its package is Microsoft.VisualStudio.TestWindow).
            if (view.GetType().Assembly.GetName().Name.IndexOf("TestWindow", StringComparison.OrdinalIgnoreCase) < 0) return null;
            return Find(view is WindowPane pane ? pane.Content as DependencyObject : view as DependencyObject);
        }

        /// <summary>The first data context under an element that is a Test Explorer view model.</summary>
        private static object Find(DependencyObject root)
        {
            if (root == null) return null;
            var pending = new Queue<DependencyObject>();
            pending.Enqueue(root);
            for (var visited = 0; pending.Count > 0 && visited < 3000; visited++)
            {
                var element = pending.Dequeue();
                if (element is FrameworkElement framework && Implements(framework.DataContext, "ITestWindowViewModel")) return framework.DataContext;
                var children = element is Visual || element is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetChildrenCount(element) : 0;
                for (var i = 0; i < children; i++) pending.Enqueue(VisualTreeHelper.GetChild(element, i));
                if (children == 0)
                    foreach (var child in LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>()) pending.Enqueue(child);
            }
            return null;
        }

        private static bool Implements(object value, string interfaceName) =>
            value != null && value.GetType().GetInterfaces().Any(i => i.Name == interfaceName);

        /// <summary>A property of an object through one of its interfaces (they may be implemented explicitly), or of its class.</summary>
        private static object Property(object target, string interfaceName, string name)
        {
            try
            {
                foreach (var type in target.GetType().GetInterfaces().Where(i => i.Name == interfaceName))
                {
                    var property = type.GetProperty(name);
                    if (property != null) return property.GetValue(target);
                }
                return target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(target);
            }
            catch (TargetInvocationException) { return null; }
        }
    }
}
