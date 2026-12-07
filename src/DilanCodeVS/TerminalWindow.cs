using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Media;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Terminal;
using Microsoft.Terminal.Wpf;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using UserControl = System.Windows.Controls.UserControl;

namespace DilanCodeVS
{
    /// <summary>The Claude Code CLI in a dockable Visual Studio window, with the Windows Terminal control that comes with VS.</summary>
    [Guid("b7c1e7d4-9c35-4f2d-a6b1-2f8e0d7c4a91")]
    public sealed class DilanTerminalWindow : ToolWindowPane
    {
        private readonly ContentControl _host = new ContentControl();
        private IDisposable _terminal;

        public DilanTerminalWindow() : base(null)
        {
            Caption = "Dilan Terminal";
            Content = _host;
        }

        static DilanTerminalWindow()
        {
            // The control lives in a VS folder that is not always in the probing path.
            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                if (new AssemblyName(args.Name).Name != "Microsoft.Terminal.Wpf") return null;
                var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"CommonExtensions\Microsoft\Terminal\Terminal.Wpf\Microsoft.Terminal.Wpf.dll");
                return File.Exists(path) ? Assembly.LoadFrom(path) : null;
            };
        }

        public bool IsRunning => _terminal != null;

        /// <summary>Replaces whatever was there with a new process.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void Start(string commandLine, string folder, IDictionary<string, string> environment)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _terminal?.Dispose();
            var view = new TerminalView(commandLine, folder, environment);
            _terminal = view;
            _host.Content = view;
        }

        /// <summary>The current environment plus the IDE one; without API keys unless they are allowed.</summary>
        internal static IDictionary<string, string> Environment(IReadOnlyDictionary<string, string> extra, bool allowApiKey)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry variable in System.Environment.GetEnvironmentVariables()) result[(string)variable.Key] = (string)variable.Value;
            foreach (var variable in extra) result[variable.Key] = variable.Value;
            DilanCodeVS.Core.Providers.ModelProvider.Apply(result, allowApiKey);
            return result;
        }

        // Visual Studio keeps Enter, Esc or the arrows: while the terminal has the focus they go to it.
        protected override bool PreProcessMessage(ref Message m)
        {
            const int keyDown = 0x100, keyUp = 0x101, character = 0x102, sysKeyDown = 0x104;
            if (_host.IsKeyboardFocusWithin && (m.Msg == keyDown || m.Msg == keyUp || m.Msg == character || m.Msg == sysKeyDown))
            {
                // Alt+F4 and the Alt menus still belong to Visual Studio.
                if (m.Msg == sysKeyDown) return base.PreProcessMessage(ref m);
                var message = new Msg { Window = m.HWnd, Message = m.Msg, WParam = m.WParam, LParam = m.LParam };
                TranslateMessage(ref message);
                DispatchMessage(ref message);
                return true;
            }
            return base.PreProcessMessage(ref m);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Msg
        {
            public IntPtr Window;
            public int Message;
            public IntPtr WParam, LParam;
            public uint Time;
            public int X, Y;
        }

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref Msg message);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref Msg message);

        protected override void Dispose(bool disposing)
        {
            if (disposing) _terminal?.Dispose();
            base.Dispose(disposing);
        }

        private sealed class TerminalView : UserControl, ITerminalConnection, IDisposable
        {
            private readonly TerminalControl _control = new TerminalControl { AutoResize = true };
            private readonly PseudoConsole _console = new PseudoConsole();
            private readonly string _commandLine, _folder;
            private readonly IDictionary<string, string> _environment;
            private bool _started;

            public event EventHandler<TerminalOutputEventArgs> TerminalOutput;

            public TerminalView(string commandLine, string folder, IDictionary<string, string> environment)
            {
                _commandLine = commandLine;
                _folder = folder;
                _environment = environment;
                Content = _control;
                _console.Output += text => TerminalOutput?.Invoke(this, new TerminalOutputEventArgs(text));
                Loaded += (s, e) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    ApplyTheme();
                    if (!_started) _control.Connection = this;
                    _control.Focus();
                };
                GotFocus += (s, e) => _control.Focus();
            }

            private void ApplyTheme()
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var background = VSColorTheme.GetThemedColor(EnvironmentColors.ToolWindowBackgroundColorKey);
                var foreground = VSColorTheme.GetThemedColor(EnvironmentColors.ToolWindowTextColorKey);
                // COLORREF: 0x00BBGGRR
                uint Ref(byte r, byte g, byte b) => (uint)(r | (g << 8) | (b << 16));
                var theme = new TerminalTheme
                {
                    DefaultBackground = Ref(background.R, background.G, background.B),
                    DefaultForeground = Ref(foreground.R, foreground.G, foreground.B),
                    DefaultSelectionBackground = Ref(38, 79, 120),
                    CursorStyle = CursorStyle.BlinkingBar,
                    ColorTable = new[]
                    {
                        Ref(12, 12, 12), Ref(197, 15, 31), Ref(19, 161, 14), Ref(193, 156, 0), Ref(0, 55, 218), Ref(136, 23, 152), Ref(58, 150, 221), Ref(204, 204, 204),
                        Ref(118, 118, 118), Ref(231, 72, 86), Ref(22, 198, 12), Ref(249, 241, 165), Ref(59, 120, 255), Ref(180, 0, 158), Ref(97, 214, 214), Ref(242, 242, 242),
                    },
                };
                _control.SetTheme(theme, "Cascadia Mono", 10, Color.FromRgb(background.R, background.G, background.B));
            }

            void ITerminalConnection.Start()
            {
                if (_started) return;
                _started = true;
                try
                {
                    _console.Start(_commandLine, _folder, _environment, (short)Math.Max(20, _control.Columns), (short)Math.Max(5, _control.Rows));
                }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    TerminalOutput?.Invoke(this, new TerminalOutputEventArgs("Could not start: " + ex.Message));
                }
            }

            void ITerminalConnection.WriteInput(string data) => _console.Write(data);
            void ITerminalConnection.Resize(uint rows, uint columns) => _console.Resize((short)columns, (short)rows);
            void ITerminalConnection.Close() => _console.Dispose();
            public void Dispose() => _console.Dispose();
        }
    }
}
