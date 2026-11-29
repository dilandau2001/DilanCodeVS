using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ClaudeCodeVS.Core.Ide
{
    /// <summary>Operaciones del IDE que el protocolo de integración necesita. Líneas y columnas en base 0.</summary>
    public interface IIdeHost
    {
        Task<IReadOnlyList<string>> GetWorkspaceFoldersAsync();
        Task OpenFileAsync(string filePath, string startText, string endText, bool makeFrontmost);
        Task<DiffResult> ShowDiffAsync(DiffRequest request, CancellationToken cancellationToken);
        Task<SelectionInfo> GetSelectionAsync();
        Task<IReadOnlyList<EditorTab>> GetOpenEditorsAsync();
        Task<IReadOnlyList<FileDiagnostics>> GetDiagnosticsAsync(string filePath);
        /// <summary>null si el documento no está abierto.</summary>
        Task<bool?> IsDirtyAsync(string filePath);
        /// <summary>null si el documento no está abierto.</summary>
        Task<bool?> SaveAsync(string filePath);
        Task CloseDiffAsync(string tabName);
        Task<int> CloseAllDiffsAsync();
    }

    public sealed class DiffRequest
    {
        public string OldFilePath { get; set; }
        public string NewFilePath { get; set; }
        public string NewContents { get; set; }
        public string TabName { get; set; }
    }

    public sealed class DiffResult
    {
        public bool Accepted { get; set; }
        /// <summary>Contenido final del lado propuesto (el usuario puede haberlo editado).</summary>
        public string FinalContents { get; set; }
    }

    public sealed class SelectionInfo
    {
        public string FilePath { get; set; }
        public string Text { get; set; } = "";
        public int StartLine { get; set; }
        public int StartCharacter { get; set; }
        public int EndLine { get; set; }
        public int EndCharacter { get; set; }
        public bool IsEmpty => string.IsNullOrEmpty(Text);
    }

    public sealed class EditorTab
    {
        public string FilePath { get; set; }
        public bool IsActive { get; set; }
        public bool IsDirty { get; set; }
        public string LanguageId { get; set; }
    }

    public sealed class FileDiagnostics
    {
        public string FilePath { get; set; }
        public List<Diagnostic> Diagnostics { get; } = new List<Diagnostic>();
    }

    public sealed class Diagnostic
    {
        public string Message { get; set; }
        /// <summary>Error, Warning o Information.</summary>
        public string Severity { get; set; }
        public int Line { get; set; }
        public int Character { get; set; }
        public string Source { get; set; }
    }
}
