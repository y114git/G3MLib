using System.Text.Json.Serialization;
using G3MLib.Modding.Resources;

namespace G3MLib.Modding.Diffing;

public enum DiffReportMode
{
	Standard,
	Full
}

/// <summary>A resource in both files whose pictures or audio could not be read in one or both of them, so whether it changed is not known.</summary>
public sealed record NotComparedResource(string Name, ContentKind Kind, bool UnreadInFirst, bool UnreadInSecond);

public sealed class DiffResourceTypeChanges
{
	public List<string> Changed { get; } = [];
	public List<string> New { get; } = [];
	public List<string> Deleted { get; } = [];
	/// <summary>Resources whose content could not be read; they are not counted as changes.</summary>
	public List<NotComparedResource> NotCompared { get; } = [];
}

public sealed class DiffTypeSummary
{
	[JsonPropertyName("changed")]
	public int Changed { get; set; }
	[JsonPropertyName("new")]
	public int New { get; set; }
	[JsonPropertyName("deleted")]
	public int Deleted { get; set; }
	[JsonPropertyName("notCompared")]
	public int NotCompared { get; set; }
}

public sealed class TextFileDiff
{
	public string ResourceType { get; set; } = "";
	public string ResourceName { get; set; } = "";
	public string FileName { get; set; } = "";
	public string UnifiedDiff { get; set; } = "";
}

public sealed class ResourceDiffSummary
{
	public Dictionary<string, DiffResourceTypeChanges> ByType { get; } = [];
	public List<TextFileDiff> TextDiffs { get; } = [];
	public int TotalChanged { get; set; }
	public int TotalNew { get; set; }
	public int TotalDeleted { get; set; }
	public int TotalNotCompared { get; set; }
	/// <summary>Files next to the data files that could not be read, with the file they belong to.</summary>
	public List<string> UnreadFiles { get; } = [];
	/// <summary>What the report could not do and how to fix it.</summary>
	public List<string> Warnings { get; } = [];
	internal Dictionary<string, Dictionary<string, ResourceContent>>? FirstContent { get; set; }
	internal Dictionary<string, Dictionary<string, ResourceContent>>? SecondContent { get; set; }
}

public sealed class DiffResult
{
	public bool Success { get; set; }
	public string? Error { get; set; }
	public int DifferenceCount { get; set; }
	public string? OutputPath { get; set; }
	public string? Mode { get; set; }
	public int? TotalChanged { get; set; }
	public int? TotalNew { get; set; }
	public int? TotalDeleted { get; set; }
	public int? TextDiffCount { get; set; }
	/// <summary>Resources in both files whose pictures or audio could not be read, so they were not compared; not part of <see cref="DifferenceCount"/>.</summary>
	public int? TotalNotCompared { get; set; }
	/// <summary>What the compare could not do, in words for the user, with what to do about it.</summary>
	public IReadOnlyList<string> Warnings { get; set; } = [];
	public Dictionary<string, DiffTypeSummary>? ByType { get; set; }
}
