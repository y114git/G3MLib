using System.Text.Json.Serialization;

namespace G3MLib.Modding.Resources;

/// <summary>Content a resource keeps apart from its record, which a data file may not be able to read.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ContentKind>))]
public enum ContentKind
{
	Pictures,
	Audio
}

/// <summary>What a picture or sound resource is made of, so a compare can tell what it could read and what it could not.</summary>
/// <param name="Shape">Hash of every property except the pictures or audio and where they are kept.</param>
/// <param name="Parts">One hash per frame, picture or sound; empty when it could not be read or there is none.</param>
/// <param name="Unread">What could not be read, or null when everything could.</param>
public sealed record ResourceContent(string Shape, string[] Parts, ContentKind? Unread)
{
	/// <summary>True when both are the same, false when they differ, null when only what could not be read might differ.</summary>
	internal bool? Matches(ResourceContent other)
	{
		// A frame or sound both sides could read still counts when it differs.
		if (Shape != other.Shape || Parts.Length != other.Parts.Length || Parts.Zip(other.Parts).Any(pair => pair.First.Length > 0 && pair.Second.Length > 0 && !string.Equals(pair.First, pair.Second, StringComparison.Ordinal)))
		{
			return false;
		}
		return Unread is null && other.Unread is null ? Parts.SequenceEqual(other.Parts, StringComparer.Ordinal) : null;
	}
}

/// <summary>A file beside the data file that hashing read or looked for, stamped before it was read.</summary>
/// <param name="Path">Full path of the file.</param>
/// <param name="Size">Size in bytes, or -1 when the file was not there.</param>
/// <param name="LastWriteUtcTicks">Last write time, or 0 when the file was not there.</param>
/// <param name="Read">False when the file was needed and could not be read.</param>
public sealed record ExternalFile(string Path, long Size, long LastWriteUtcTicks, bool Read);

/// <summary>What <see cref="ResourceHashService.HashAllWithContent"/> returns: the hashes <see cref="ResourceHashService.HashAll"/> gives, which pictures and sounds could be read, and which files beside the data file were read.</summary>
public sealed class ResourceHashSet
{
	/// <summary>Hash per resource type and name, as <see cref="ResourceHashService.HashAll"/> returns them.</summary>
	public required Dictionary<string, Dictionary<string, string>> Hashes { get; init; }

	/// <summary>Content per resource type and name, for sprites, backgrounds, tilesets, fonts and sounds.</summary>
	public required Dictionary<string, Dictionary<string, ResourceContent>> Content { get; init; }

	/// <summary>Texture group, audio group and streamed sound files the hashes depend on, in path order.</summary>
	public required IReadOnlyList<ExternalFile> ExternalFiles { get; init; }
}
