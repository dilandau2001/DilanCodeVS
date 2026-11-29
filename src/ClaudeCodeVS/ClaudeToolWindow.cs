using System;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;

namespace ClaudeCodeVS
{
    [Guid("d4c1f7a2-5b8e-4a6d-b3f9-0e2a7c5d9b41")]
    public sealed class ClaudeToolWindow : ToolWindowPane
    {
        public ClaudeToolWindow() : base(null)
        {
            Caption = "Claude Code";
            Content = Chat = new ChatControl(ClaudeCodePackage.Instance);
        }

        internal ChatControl Chat { get; }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Chat.Dispose();
            base.Dispose(disposing);
        }
    }
}
