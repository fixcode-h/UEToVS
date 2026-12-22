using System.Collections.Generic;

namespace UEToVS.Contracts
{
    /// <summary>v0.13.0: find a literal text in the indexed source files ("Text" tab of Search Everywhere).</summary>
    public sealed class TextSearchRequest
    {
        public string Text { get; set; }
        public bool MatchCase { get; set; }
        public bool WholeWord { get; set; }
        public bool IncludeNonProject { get; set; }
        /// <summary>Lines returned at most.</summary>
        public int MaxResults { get; set; } = 200;
        /// <summary>Lines of one file returned at most.</summary>
        public int MaxPerFile { get; set; } = 50;
    }

    public sealed class TextSearchHit
    {
        public string FilePath { get; set; }
        public ItemOrigin Origin { get; set; }
        /// <summary>0-based.</summary>
        public int Line { get; set; }
        public int Column { get; set; }
        public int Length { get; set; }
        /// <summary>The line without its indentation, cut around the match when long.</summary>
        public string Preview { get; set; }
        /// <summary>Where the match starts in <see cref="Preview"/>.</summary>
        public int PreviewColumn { get; set; }
    }

    public enum TextIndexState : byte
    {
        Ready = 0,
        /// <summary>Still being built or brought up to date: results may be incomplete.</summary>
        Building = 1,
        /// <summary>Switched off in the settings.</summary>
        Disabled = 2,
    }

    public sealed class TextSearchResponse
    {
        public List<TextSearchHit> Hits { get; set; } = new List<TextSearchHit>();
        public int FilesWithHits { get; set; }
        /// <summary>More lines matched than <see cref="TextSearchRequest.MaxResults"/>.</summary>
        public bool Truncated { get; set; }
        /// <summary>Files outside the project that may contain the text and were not looked at (IncludeNonProject = false).</summary>
        public int NonProjectCandidates { get; set; }
        /// <summary>The text has fewer than two characters: nothing was searched.</summary>
        public bool TooShort { get; set; }
        public TextIndexState State { get; set; }
        public int FilesIndexed { get; set; }
        /// <summary>While <see cref="State"/> is Building: files of this run done / in total.</summary>
        public int FilesDone { get; set; }
        public int FilesTotal { get; set; }
        public double ElapsedMs { get; set; }
    }

    /// <summary>Size and state of the full-text index, for the settings page and the performance panel.</summary>
    public sealed class TextIndexStatus
    {
        public TextIndexState State { get; set; }
        public int Files { get; set; }
        public int Shards { get; set; }
        public int Pending { get; set; }
        public long DiskBytes { get; set; }
        public int FilesDone { get; set; }
        public int FilesTotal { get; set; }
    }
}
