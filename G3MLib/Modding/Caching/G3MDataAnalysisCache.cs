using System.Text.Json.Serialization;
using G3MLib.Modding.Resources;

namespace G3MLib.Modding.Caching;

public sealed class G3MDataAnalysisCache
{
	[JsonPropertyName("dataInfo")]
	public DataFileInfo DataInfo { get; set; } = new DataFileInfo();

	[JsonPropertyName("resourceHashes")]
	public Dictionary<string, Dictionary<string, string>> ResourceHashes { get; set; } = [];

	[JsonPropertyName("resourceNameCounts")]
	public Dictionary<string, Dictionary<string, int>> ResourceNameCounts { get; set; } = [];

	[JsonPropertyName("orderSensitiveNames")]
	public Dictionary<string, List<string>> OrderSensitiveNames { get; set; } = [];

	/// <summary>What the picture and sound hashes could read, as <see cref="ResourceHashService.HashAllWithContent"/> gives it; null in a cache written without it.</summary>
	[JsonPropertyName("content")]
	public Dictionary<string, Dictionary<string, ResourceContent>>? Content { get; set; }

	/// <summary>Size and write time of each texture group, audio group and streamed audio file the hashes read, so a change to one rebuilds the cache.</summary>
	[JsonPropertyName("externalFiles")]
	public List<ExternalFile>? ExternalFiles { get; set; }

	[JsonPropertyName("infoSnapshot")]
	public G3MDataInfoSnapshot? InfoSnapshot { get; set; }
}
