using System.Text.Json.Serialization;

namespace G3MLib.Modding.Caching;

public sealed class G3MDataInfoSnapshot
{
	internal IReadOnlyList<string>? AudioGroupFiles { get; set; }

	[JsonPropertyName("file")]
	public string File { get; set; } = "";

	[JsonPropertyName("size")]
	public long Size { get; set; }

	[JsonPropertyName("game")]
	public string Game { get; set; } = "Unknown";

	[JsonPropertyName("bytecodeVersion")]
	public int BytecodeVersion { get; set; }

	[JsonPropertyName("version")]
	public string? Version { get; set; }

	[JsonPropertyName("generalInfo")]
	public GeneralInfoData? GeneralInfo { get; set; }

	[JsonPropertyName("resourceCounts")]
	public Dictionary<string, int> ResourceCounts { get; set; } = [];

	[JsonPropertyName("variablesByInstanceType")]
	public Dictionary<string, int> VariablesByInstanceType { get; set; } = [];

	[JsonPropertyName("firstFunction")]
	public string? FirstFunction { get; set; }

	[JsonPropertyName("lastFunction")]
	public string? LastFunction { get; set; }

	[JsonPropertyName("topLevelCodeCount")]
	public int TopLevelCodeCount { get; set; }

	[JsonPropertyName("childCodeCount")]
	public int ChildCodeCount { get; set; }

	[JsonPropertyName("audioGroups")]
	public List<string> AudioGroups { get; set; } = [];

	[JsonPropertyName("extensions")]
	public List<string> Extensions { get; set; } = [];

	[JsonPropertyName("roomOrderPreview")]
	public List<string> RoomOrderPreview { get; set; } = [];

	[JsonPropertyName("roomOrderCount")]
	public int RoomOrderCount { get; set; }
}
