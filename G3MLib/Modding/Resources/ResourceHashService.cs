using System.Globalization;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using G3MLib.DataFile;
using G3MLib.DataFile.Decompiler;
using G3MLib.DataFile.Models;
using G3MLib.DataFile.Project;
using G3MLib.DataFile.Util;

namespace G3MLib.Modding.Resources;

public static partial class ResourceHashService
{

	public static Dictionary<string, Dictionary<string, string>> HashAll(GameMakerData data, string? dataFilePath = null)
		=> Hash(data, dataFilePath, null).Hashes;

	/// <summary>
	/// Hashes every resource as <see cref="HashAll"/> does and records what the pictures of sprites, backgrounds, tilesets and fonts and the audio of sounds are,
	/// and which of them could not be read, such as pages and audio kept in files that are not next to the data file. Streamed sound files are read too.
	/// </summary>
	public static ResourceHashSet HashAllWithContent(GameMakerData data, string? dataFilePath = null)
		=> Hash(data, dataFilePath, new ContentSink());

	// Collects the content checks; only HashAllWithContent passes one, so HashAll does no more work than before.
	private sealed class ContentSink
	{
		public readonly ConcurrentDictionary<string, ExternalFile> Files = new(StringComparer.Ordinal);
		public readonly Dictionary<string, Dictionary<string, ResourceContent>> Content = new(StringComparer.Ordinal);
	}

	// Taken before the file is read: a file that changes while it is read gets a newer time than its stamp, so a cache made from it is not reused.
	private static ExternalFile Stamp(string path)
	{
		// A full path, so the cache check does not depend on the working folder.
		path = Path.GetFullPath(path);
		var info = new FileInfo(path);
		return info.Exists ? new ExternalFile(path, info.Length, info.LastWriteTimeUtc.Ticks, true) : new ExternalFile(path, -1, 0, false);
	}

	// The content checks travel with their hash dictionary, so hashes handed on (from a cache or a shared original) keep them without new parameters.
	private static readonly ConditionalWeakTable<Dictionary<string, Dictionary<string, string>>, ResourceHashSet> Sets = new();

	internal static ResourceHashSet? SetOf(Dictionary<string, Dictionary<string, string>> hashes) => Sets.TryGetValue(hashes, out var set) ? set : null;

	internal static void Remember(ResourceHashSet set) => Sets.AddOrUpdate(set.Hashes, set);

	private static ResourceHashSet Hash(GameMakerData data, string? dataFilePath, ContentSink? sink)
	{
		ArgumentNullException.ThrowIfNull(data);
		var pageIndexMap = BuildPageIndexMap(data);
		var pixels = HashTexturePixels(data, pageIndexMap, sink);
		var hashes = new Dictionary<string, Dictionary<string, string>>
		{
			["GeneralInfo"] = HashGeneralInfo(data),
			["Options"] = HashOptions(data),
			["GlobalScripts"] = HashGlobalScripts(data),
			["Scripts"] = HashScripts(data),
			["Language"] = HashLanguage(data),
			["FeatureFlags"] = HashFeatureFlags(data),
			["Tags"] = HashTags(data),
			["FilterEffects"] = HashFilterEffects(data),
			["AudioGroups"] = HashAudioGroups(data),
			["EmbeddedAudio"] = HashEmbeddedAudio(data),
			["TextureGroupInfo"] = HashTextureGroupInfo(data),
			["EmbeddedTextures"] = HashEmbeddedTextures(data),
			["TexturePageItems"] = HashTexturePageItems(data),
			["EmbeddedImages"] = HashEmbeddedImages(data),
			["Sprites"] = HashSprites(data, pageIndexMap, pixels, sink),
			["Backgrounds"] = HashBackgrounds(data, pageIndexMap, pixels, sink),
			["Fonts"] = HashFonts(data, pixels, sink),
			["Sounds"] = HashSounds(data, dataFilePath, sink),
			["Paths"] = HashPaths(data),
			["Tilesets"] = HashTilesets(data, pageIndexMap, pixels, sink),
			["TilesetProperties"] = HashTilesetProperties(data),
			["Shaders"] = HashShaders(data),
			["Timelines"] = HashTimelines(data),
			["GameObjects"] = HashGameObjects(data),
			["Rooms"] = HashRooms(data),
			["AnimationCurves"] = HashAnimationCurves(data),
			["ParticleSystemEmitters"] = HashParticleSystemEmitters(data),
			["ParticleSystems"] = HashParticleSystems(data),
			["Sequences"] = HashSequences(data),
			["CodeEntries"] = HashCodeEntries(data),
			["Extensions"] = HashExtensions(data)
		};
		var set = new ResourceHashSet
		{
			Hashes = hashes,
			Content = sink?.Content ?? [],
			ExternalFiles = sink is null ? [] : [.. sink.Files.Values.OrderBy(file => file.Path, StringComparer.Ordinal)]
		};
		if (sink is not null)
		{
			Remember(set);
		}
		return set;
	}

	private static void AddContent<T>(ContentSink? sink, string type, IList<T>? items, IReadOnlyDictionary<T, ResourceContent> content) where T : class, GameMakerNamedResource
	{
		if (sink is null || items is null)
		{
			return;
		}
		// Resources that share a name are one entry, as in HashesByName.
		sink.Content[type] = items.Where(item => item != null && content.ContainsKey(item)).GroupBy(item => item.Name.Content, StringComparer.Ordinal)
			.ToDictionary(group => group.Key, group => group.Skip(1).Any() ? Combine([.. group.Select(item => content[item])]) : content[group.First()], StringComparer.Ordinal);
	}

	private static ResourceContent Combine(IReadOnlyList<ResourceContent> all) =>
		new(HexHash(Encoding.UTF8.GetBytes(string.Join('\n', all.Select(c => c.Shape)))), [.. all.SelectMany(c => c.Parts)], all.Select(c => c.Unread).FirstOrDefault(unread => unread is not null));

	// The pixels of a frame or picture, or "" when its page could not be read or it has no picture. A region outside a readable page keeps its "invalid" hash,
	// which holds its place, so a frame moved there still compares.
	private static string PicturePart(GameMakerTexturePageItem? tpi, string? hash, PixelHashes pixels) =>
		tpi?.TexturePage is { } page && pixels.Readable.GetValueOrDefault(page) && !string.IsNullOrEmpty(hash) ? hash : "";

	private static string HexHash(byte[] data)
	{
		return Convert.ToHexStringLower(SHA256.HashData(data));
	}

	private static string HexHash(ReadOnlySpan<byte> data)
	{
		return Convert.ToHexStringLower(SHA256.HashData(data));
	}

	private static string JsonHash(Action<Utf8JsonWriter> writeAction)
	{
		using var ms = new MemoryStream();
		using (var w = new Utf8JsonWriter(ms))
		{
			writeAction(w);
		}
		return HexHash(ms.GetBuffer().AsSpan(0, (int)ms.Length));
	}

	private static string CanonicalJsonHash<T>(T value)
	{
		using var document = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(value, ProjectContext.JsonOptions));
		return JsonHash(writer => WriteCanonicalJson(writer, document.RootElement));
	}

	private static void WriteCanonicalJson(Utf8JsonWriter writer, JsonElement element)
	{
		switch (element.ValueKind)
		{
			case JsonValueKind.Object:
				writer.WriteStartObject();
				foreach (var property in element.EnumerateObject().OrderBy(static property => property.Name, StringComparer.Ordinal))
				{
					writer.WritePropertyName(property.Name);
					WriteCanonicalJson(writer, property.Value);
				}
				writer.WriteEndObject();
				break;
			case JsonValueKind.Array:
				writer.WriteStartArray();
				foreach (var item in element.EnumerateArray())
				{
					WriteCanonicalJson(writer, item);
				}
				writer.WriteEndArray();
				break;
			default:
				element.WriteTo(writer);
				break;
		}
	}

	private static Dictionary<string, string> HashEmbeddedAudio(GameMakerData data)
	{
		if (data.EmbeddedAudio == null)
		{
			return [];
		}
		var result = new ConcurrentDictionary<string, string>();
		CancellableParallel.For(0, data.EmbeddedAudio.Count, delegate (int i)
		{
			var gameMakerEmbeddedAudio = data.EmbeddedAudio[i];
			var key = $"audio_{i:D4}";
			var secondData = gameMakerEmbeddedAudio?.ReadDataWithoutKeeping() ?? [];
			result[key] = HexHash(secondData);
		});
		return new Dictionary<string, string>(result, StringComparer.OrdinalIgnoreCase);
	}

	private static Dictionary<string, string> HashEmbeddedTextures(GameMakerData data)
	{
		if (data.EmbeddedTextures == null)
		{
			return [];
		}
		var result = new ConcurrentDictionary<string, string>();
		CancellableParallel.For(0, data.EmbeddedTextures.Count, delegate (int i)
		{
			var gameMakerEmbeddedTexture = data.EmbeddedTextures[i];
			if (gameMakerEmbeddedTexture != null)
			{
				result[$"texture_{i:D4}"] = HashEmbeddedTexture(gameMakerEmbeddedTexture);
			}
		});
		return new Dictionary<string, string>(result, StringComparer.OrdinalIgnoreCase);
	}

	private static string HashEmbeddedTexture(GameMakerEmbeddedTexture texture)
	{
		var name = Encoding.UTF8.GetBytes(texture.Name?.Content ?? string.Empty);
		// An external page is what the data file records about it; its picture is in the texture group file, which a patch does not carry.
		var format = Encoding.UTF8.GetBytes(texture.TextureExternal ? "external" : texture.TextureData?.Image?.Format.ToString() ?? string.Empty);
		byte[] image = texture.TextureExternal
			? [.. BitConverter.GetBytes(texture.TextureWidth), .. BitConverter.GetBytes(texture.TextureHeight), .. BitConverter.GetBytes(texture.IndexInGroup), .. BitConverter.GetBytes(texture.ExternalBlockSize)]
			: texture.TextureData?.Image?.GetData() ?? [];
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		Span<byte> intBuffer = stackalloc byte[4];
		Span<byte> uintBuffer = stackalloc byte[4];
		BinaryPrimitives.WriteInt32LittleEndian(intBuffer, name.Length);
		hash.AppendData(intBuffer);
		hash.AppendData(name);
		BinaryPrimitives.WriteUInt32LittleEndian(uintBuffer, texture.Scaled);
		hash.AppendData(uintBuffer);
		BinaryPrimitives.WriteUInt32LittleEndian(uintBuffer, texture.GeneratedMips);
		hash.AppendData(uintBuffer);
		BinaryPrimitives.WriteInt32LittleEndian(intBuffer, format.Length);
		hash.AppendData(intBuffer);
		hash.AppendData(format);
		BinaryPrimitives.WriteInt32LittleEndian(intBuffer, image.Length);
		hash.AppendData(intBuffer);
		hash.AppendData(image);
		return Convert.ToHexStringLower(hash.GetHashAndReset());
	}

	private static Dictionary<string, string> HashGeneralInfo(GameMakerData data)
	{
		if (data.GeneralInfo == null)
		{
			return [];
		}
		var gi = data.GeneralInfo;
		var hash = JsonHash(delegate (Utf8JsonWriter w)
		{
			w.WriteStartObject();
			w.WriteBoolean("isDebuggerDisabled", gi.IsDebuggerDisabled);
			w.WriteNumber("bytecodeVersion", gi.BytecodeVersion);
			w.WriteString("fileName", gi.FileName?.Content ?? "");
			w.WriteString("config", gi.Config?.Content ?? "");
			w.WriteNumber("lastObj", gi.LastObj);
			w.WriteNumber("lastTile", gi.LastTile);
			w.WriteNumber("gameID", gi.GameID);
			w.WriteString("name", gi.Name?.Content ?? "");
			w.WriteNumber("major", gi.Major);
			w.WriteNumber("minor", gi.Minor);
			w.WriteNumber("release", gi.Release);
			w.WriteNumber("build", gi.Build);
			w.WriteNumber("defaultWindowWidth", gi.DefaultWindowWidth);
			w.WriteNumber("defaultWindowHeight", gi.DefaultWindowHeight);
			w.WriteNumber("infoFlags", (uint)gi.Info);
			w.WriteNumber("licenseCRC32", gi.LicenseCRC32);
			w.WriteNumber("timestamp", gi.Timestamp);
			w.WriteString("displayName", gi.DisplayName?.Content ?? "");
			w.WriteNumber("activeTargets", gi.ActiveTargets);
			w.WriteNumber("steamAppID", gi.SteamAppID);
			w.WritePropertyName("roomOrder");
			w.WriteStartArray();
			foreach (var item in gi.RoomOrder)
			{
				w.WriteStringValue(item?.Resource?.Name?.Content ?? "");
			}
			w.WriteEndArray();
			if (gi.Major >= 2)
			{
				w.WriteNumber("gms2FPS", gi.GMS2FPS);
			}
			w.WriteEndObject();
		});
		return new Dictionary<string, string> { ["GeneralInfo"] = hash };
	}

	// The hash of a name that several resources share covers each of them, in list order
	private static Dictionary<string, string> HashesByName<T>(IList<T> items, IReadOnlyDictionary<T, string> hashes) where T : class, GameMakerNamedResource
	{
		return items.Where(item => item != null && hashes.ContainsKey(item)).GroupBy(item => item.Name.Content, StringComparer.Ordinal)
			.ToDictionary(group => group.Key, group => group.Skip(1).Any() ? HexHash(Encoding.UTF8.GetBytes(string.Join('\n', group.Select(item => hashes[item])))) : hashes[group.First()], StringComparer.Ordinal);
	}

	private static Dictionary<string, string> HashAudioGroups(GameMakerData data)
	{
		if (data.AudioGroups == null)
		{
			return [];
		}
		var result = new ConcurrentDictionary<GameMakerAudioGroup, string>(ReferenceEqualityComparer.Instance);
		CancellableParallel.ForEach(data.AudioGroups, delegate (GameMakerAudioGroup ag)
		{
			if (ag?.Name?.Content != null)
			{
				var value = JsonHash(delegate (Utf8JsonWriter w)
				{
					w.WriteStartObject();
					w.WriteString("name", ag.Name.Content);
					if (ag.Path != null)
					{
						w.WriteString("path", ag.Path.Content ?? "");
					}
					w.WriteEndObject();
				});
				result[ag] = value;
			}
		});
		return HashesByName(data.AudioGroups, result);
	}

	private static Dictionary<string, string> HashTextureGroupInfo(GameMakerData data)
	{
		if (data.TextureGroupInfo == null)
		{
			return [];
		}
		var result = new ConcurrentDictionary<GameMakerTextureGroupInfo, string>(ReferenceEqualityComparer.Instance);
		CancellableParallel.ForEach(data.TextureGroupInfo, delegate (GameMakerTextureGroupInfo tg)
		{
			if (tg?.Name?.Content != null)
			{
				var value = JsonHash(delegate (Utf8JsonWriter w)
				{
					w.WriteStartObject();
					w.WriteString("name", tg.Name.Content);
					if (data.IsVersionAtLeast(2022u, 9u))
					{
						if (tg.Directory != null)
						{
							w.WriteString("directory", tg.Directory.Content ?? "");
						}
						if (tg.Extension != null)
						{
							w.WriteString("extension", tg.Extension.Content ?? "");
						}
						w.WriteNumber("loadType", (int)tg.LoadType);
					}
					w.WriteStartArray("texturePages");
					if (tg.TexturePages != null)
					{
						foreach (var current in tg.TexturePages)
						{
							if (current.Resource?.Name?.Content != null)
							{
								w.WriteStringValue(current.Resource.Name.Content);
							}
						}
					}
					w.WriteEndArray();
					w.WriteStartArray("sprites");
					if (tg.Sprites != null)
					{
						foreach (var current2 in tg.Sprites)
						{
							if (current2.Resource?.Name?.Content != null)
							{
								w.WriteStringValue(current2.Resource.Name.Content);
							}
						}
					}
					w.WriteEndArray();
					w.WriteStartArray("fonts");
					if (tg.Fonts != null)
					{
						foreach (var current3 in tg.Fonts)
						{
							if (current3.Resource?.Name?.Content != null)
							{
								w.WriteStringValue(current3.Resource.Name.Content);
							}
						}
					}
					w.WriteEndArray();
					w.WriteStartArray("tilesets");
					if (tg.Tilesets != null)
					{
						foreach (var current4 in tg.Tilesets)
						{
							if (current4.Resource?.Name?.Content != null)
							{
								w.WriteStringValue(current4.Resource.Name.Content);
							}
						}
					}
					w.WriteEndArray();
					w.WriteEndObject();
				});
				result[tg] = value;
			}
		});
		return HashesByName(data.TextureGroupInfo, result);
	}

	private static Dictionary<string, string> HashFeatureFlags(GameMakerData data)
	{
		if (data.FeatureFlags?.List == null)
		{
			return [];
		}
		var hash = JsonHash(delegate (Utf8JsonWriter w)
		{
			w.WriteStartObject();
			w.WriteStartArray("flags");
			foreach (var current in data.FeatureFlags.List.Select(f => f?.Content ?? "").OrderBy(f => f, StringComparer.Ordinal))
			{
				w.WriteStringValue(current);
			}
			w.WriteEndArray();
			w.WriteEndObject();
		});
		return new Dictionary<string, string> { ["FeatureFlags"] = hash };
	}

	private static Dictionary<string, string> HashLanguage(GameMakerData data)
	{
		if (data.Language == null)
		{
			return [];
		}
		var hash = JsonHash(delegate (Utf8JsonWriter w)
		{
			w.WriteStartObject();
			w.WriteNumber("unknown1", data.Language.Unknown1);
			w.WriteStartArray("entryIds");
			foreach (var item in data.Language.EntryIDs ?? [])
			{
				w.WriteStringValue(item?.Content ?? "");
			}
			w.WriteEndArray();
			w.WriteStartArray("languages");
			foreach (var current in data.Language.Languages ?? [])
			{
				if (current != null)
				{
					w.WriteStartObject();
					w.WriteString("name", current.Name?.Content ?? "");
					w.WriteString("region", current.Region?.Content ?? "");
					w.WriteStartArray("entries");
					foreach (var listItem2 in current.Entries ?? [])
					{
						w.WriteStringValue(listItem2?.Content ?? "");
					}
					w.WriteEndArray();
					w.WriteEndObject();
				}
			}
			w.WriteEndArray();
			w.WriteEndObject();
		});
		return new Dictionary<string, string> { ["Language"] = hash };
	}

	private static Dictionary<string, string> HashTags(GameMakerData data)
	{
		if (data.Tags == null)
		{
			return [];
		}
		var hash = JsonHash(delegate (Utf8JsonWriter w)
		{
			w.WriteStartObject();
			w.WriteStartArray("tags");
			if (data.Tags.Tags != null)
			{
				foreach (var current in data.Tags.Tags.Select(t => t?.Content ?? "").OrderBy(t => t, StringComparer.Ordinal))
				{
					w.WriteStringValue(current);
				}
			}
			w.WriteEndArray();
			w.WriteStartArray("assetTags");
			if (data.Tags.AssetTags != null)
			{
				foreach (var (value, gameMakerSimpleListString, tuple2) in data.Tags.AssetTags.Select<KeyValuePair<int, GameMakerSimpleListString>, (int AssetId, GameMakerSimpleListString Tags, (string Type, string Name) Decoded)>(kvp => (kvp.Key, kvp.Value, DecodeAssetTagId(data, kvp.Key))).OrderBy(e => e.Decoded.Type, StringComparer.Ordinal).ThenBy(e => e.Decoded.Name, StringComparer.Ordinal)
					.ThenBy(e => e.AssetId))
				{
					w.WriteStartObject();
					w.WriteString("assetType", tuple2.Type);
					w.WriteString("assetName", tuple2.Name);
					if (string.IsNullOrEmpty(tuple2.Name))
					{
						w.WriteNumber("assetId", value);
					}
					w.WriteStartArray("tags");
					foreach (var current2 in (gameMakerSimpleListString ?? []).Select(t => t?.Content ?? "").OrderBy(t => t, StringComparer.Ordinal))
					{
						w.WriteStringValue(current2);
					}
					w.WriteEndArray();
					w.WriteEndObject();
				}
			}
			w.WriteEndArray();
			w.WriteEndObject();
		});
		return new Dictionary<string, string> { ["Tags"] = hash };
	}

	private static Dictionary<string, string> HashFilterEffects(GameMakerData data)
	{
		if (data.FilterEffects == null)
		{
			return [];
		}
		var result = new ConcurrentDictionary<GameMakerFilterEffect, string>(ReferenceEqualityComparer.Instance);
		CancellableParallel.ForEach(data.FilterEffects, delegate (GameMakerFilterEffect effect)
		{
			if (effect?.Name?.Content != null)
			{
				var value = JsonHash(delegate (Utf8JsonWriter w)
				{
					w.WriteStartObject();
					w.WriteString("name", effect.Name.Content);
					w.WriteString("value", effect.Value?.Content ?? "");
					w.WriteEndObject();
				});
				result[effect] = value;
			}
		});
		return HashesByName(data.FilterEffects, result);
	}

	private static (string Type, string Name) DecodeAssetTagId(GameMakerData data, int assetId)
	{
		var type = (ResourceType)(assetId >> 24);
		var rawIndex = assetId & 0xFFFFFF;
		var index = (type == ResourceType.Script) ? (rawIndex - 100000) : rawIndex;
		return (Type: type.ToString(), Name: ResourceAssetUtil.GetAssetNameByTagType(data, type, index) ?? "");
	}

	private static Dictionary<string, string> HashTexturePageItems(GameMakerData data)
	{
		if (data.TexturePageItems == null)
		{
			return [];
		}
		Dictionary<GameMakerEmbeddedTexture, int> embeddedTextureIndices = [];
		if (data.EmbeddedTextures != null)
		{
			for (var i = 0; i < data.EmbeddedTextures.Count; i++)
			{
				embeddedTextureIndices[data.EmbeddedTextures[i]] = i;
			}
		}
		var hash = JsonHash(delegate (Utf8JsonWriter w)
		{
			w.WriteStartObject();
			w.WriteStartArray("items");
			for (var j = 0; j < data.TexturePageItems.Count; j++)
			{
				var gameMakerTexturePageItem = data.TexturePageItems[j];
				if (gameMakerTexturePageItem == null)
				{
					w.WriteNullValue();
				}
				else
				{
					w.WriteStartObject();
					w.WriteNumber("index", j);
					w.WriteString("name", gameMakerTexturePageItem.Name?.Content ?? "");
					w.WriteNumber("texturePageIndex", (gameMakerTexturePageItem.TexturePage != null && embeddedTextureIndices.TryGetValue(gameMakerTexturePageItem.TexturePage, out var value)) ? value : (-1));
					w.WriteNumber("sourceX", gameMakerTexturePageItem.SourceX);
					w.WriteNumber("sourceY", gameMakerTexturePageItem.SourceY);
					w.WriteNumber("sourceWidth", gameMakerTexturePageItem.SourceWidth);
					w.WriteNumber("sourceHeight", gameMakerTexturePageItem.SourceHeight);
					w.WriteNumber("targetX", gameMakerTexturePageItem.TargetX);
					w.WriteNumber("targetY", gameMakerTexturePageItem.TargetY);
					w.WriteNumber("targetWidth", gameMakerTexturePageItem.TargetWidth);
					w.WriteNumber("targetHeight", gameMakerTexturePageItem.TargetHeight);
					w.WriteNumber("boundingWidth", gameMakerTexturePageItem.BoundingWidth);
					w.WriteNumber("boundingHeight", gameMakerTexturePageItem.BoundingHeight);
					w.WriteEndObject();
				}
			}
			w.WriteEndArray();
			w.WriteEndObject();
		});
		return new Dictionary<string, string> { ["TexturePageItems"] = hash };
	}

	private sealed record PixelHashes(ConcurrentDictionary<(int, ushort, ushort, ushort, ushort), string> Frames, ConcurrentDictionary<GameMakerTexturePageItem, string> Textures, ConcurrentDictionary<GameMakerEmbeddedTexture, bool> Readable);

	private sealed class PageWork
	{
		public int Index = -1;
		public HashSet<(ushort X, ushort Y, ushort W, ushort H)>? Frames;
		public List<GameMakerTexturePageItem>? Textures;
	}

	// Hashes the pixels of every sprite frame and font texture, decoding each texture page once.
	private static PixelHashes HashTexturePixels(GameMakerData data, Dictionary<GameMakerEmbeddedTexture, int> pageIndexMap, ContentSink? sink)
	{
		var frameHashes = new ConcurrentDictionary<(int, ushort, ushort, ushort, ushort), string>();
		var textureHashes = new ConcurrentDictionary<GameMakerTexturePageItem, string>(ReferenceEqualityComparer.Instance);
		var readable = new ConcurrentDictionary<GameMakerEmbeddedTexture, bool>(ReferenceEqualityComparer.Instance);
		var work = new Dictionary<GameMakerEmbeddedTexture, PageWork>(ReferenceEqualityComparer.Instance);
		if (data.Sprites != null)
		{
			foreach (var (index, regions) in CollectRegionsPerPage(data, pageIndexMap))
			{
				var page = data.EmbeddedTextures[index];
				if (page is null)
				{
					foreach (var (x, y, w, h) in regions)
					{
						frameHashes[(index, x, y, w, h)] = "";
					}
					continue;
				}
				if (!work.TryGetValue(page, out var entry))
				{
					work[page] = entry = new PageWork();
				}
				entry.Index = index;
				entry.Frames = regions;
			}
		}
		// Font pictures are part of the font hash; background pictures only of the content checks.
		IEnumerable<GameMakerTexturePageItem?> pictures = (data.Fonts ?? []).Where(font => font?.Name?.Content != null).Select(font => font.Texture);
		if (sink is not null)
		{
			pictures = pictures.Concat((data.Backgrounds ?? []).Where(bg => bg?.Name?.Content != null).Select(bg => bg.Texture));
		}
		foreach (var tpi in pictures)
		{
			if (tpi?.TexturePage is { } page)
			{
				if (!work.TryGetValue(page, out var entry))
				{
					work[page] = entry = new PageWork();
				}
				(entry.Textures ??= []).Add(tpi);
			}
		}
		CancellableParallel.ForEach(work, new ParallelOptions
		{
			MaxDegreeOfParallelism = Math.Min(16, Environment.ProcessorCount)
		}, delegate (KeyValuePair<GameMakerEmbeddedTexture, PageWork> item)
		{
			var (page, entry) = item;
			var (width, height, bgra) = ReadPage(page, readable, sink);
			foreach (var (x, y, w, h) in entry.Frames ?? [])
			{
				var hash = "";
				if (bgra is not null)
				{
					TryHashTextureRegionPixels(bgra, new TextureRegion(entry.Index, width, height, x, y, w, h), out hash);
				}
				frameHashes[(entry.Index, x, y, w, h)] = hash;
			}
			foreach (var tpi in entry.Textures ?? [])
			{
				textureHashes[tpi] = bgra is null ? "" : HashTextureRegion(tpi, width, height, bgra);
			}
		});
		return new PixelHashes(frameHashes, textureHashes, readable);
	}

	// An external page that cannot be loaded gives a blank placeholder: it is hashed as before, but its pixels do not count as read.
	private static (int Width, int Height, byte[]? Pixels) ReadPage(GameMakerEmbeddedTexture page, ConcurrentDictionary<GameMakerEmbeddedTexture, bool> readable, ContentSink? sink)
	{
		var stamp = sink is not null && page.TextureExternal && page.ExternalTexturePath is { } path ? Stamp(path) : null;
		var ok = false;
		var result = (0, 0, (byte[]?)null);
		try
		{
			if (page.TextureData?.Image is { } image)
			{
				result = GetBgraPixels(image);
				ok = !page.TextureExternal || page.TextureLoaded;
			}
		}
		catch (Exception ex) when (!ModdingCancellation.IsCancellation(ex) && !GameMakerIO.IsOutOfMemory(ex))
		{
			LogService.Log($"Texture page {page.Name?.Content} could not be read: {ex.Message}");
		}
		readable[page] = ok;
		if (stamp is not null && sink is not null)
		{
			sink.Files[stamp.Path] = stamp with { Read = ok };
		}
		return result;
	}

	private static Dictionary<string, string> HashSprites(GameMakerData data, Dictionary<GameMakerEmbeddedTexture, int> pageIndexMap, PixelHashes pixels, ContentSink? sink)
	{
		if (data.Sprites == null)
		{
			return [];
		}
		var frameHashes = pixels.Frames;
		var result = new ConcurrentDictionary<GameMakerSprite, string>(ReferenceEqualityComparer.Instance);
		var content = new ConcurrentDictionary<GameMakerSprite, ResourceContent>(ReferenceEqualityComparer.Instance);
		CancellableParallel.ForEach(data.Sprites, delegate (GameMakerSprite gameMakerSprite)
		{
			if (gameMakerSprite?.Name?.Content != null)
			{
				result[gameMakerSprite] = JsonHash(w => WriteSprite(w, gameMakerSprite, pageIndexMap, frameHashes, shape: false));
				if (sink is not null)
				{
					var parts = (gameMakerSprite.Textures ?? []).Select(texture => PicturePart(texture?.Texture, FrameHash(texture?.Texture, pageIndexMap, frameHashes), pixels)).ToArray();
					var unread = (gameMakerSprite.Textures ?? []).Zip(parts).Any(pair => pair.First?.Texture != null && pair.Second.Length == 0);
					content[gameMakerSprite] = new ResourceContent(JsonHash(w => WriteSprite(w, gameMakerSprite, pageIndexMap, frameHashes, shape: true)), parts, unread ? ContentKind.Pictures : null);
				}
			}
		});
		AddContent(sink, "Sprites", data.Sprites, content);
		return HashesByName(data.Sprites, result);
	}

	private static string? FrameHash(GameMakerTexturePageItem? tpi, Dictionary<GameMakerEmbeddedTexture, int> pageIndexMap, ConcurrentDictionary<(int, ushort, ushort, ushort, ushort), string> frameHashes) =>
		tpi?.TexturePage != null && pageIndexMap.TryGetValue(tpi.TexturePage, out var page) && frameHashes.TryGetValue((page, tpi.SourceX, tpi.SourceY, tpi.SourceWidth, tpi.SourceHeight), out var hash) ? hash : null;

	private static void WriteSprite(Utf8JsonWriter w, GameMakerSprite gameMakerSprite, Dictionary<GameMakerEmbeddedTexture, int> pageIndexMap, ConcurrentDictionary<(int, ushort, ushort, ushort, ushort), string> frameHashes, bool shape)
	{
		w.WriteStartObject();
		w.WriteString("name", gameMakerSprite.Name.Content);
		w.WriteNumber("width", gameMakerSprite.Width);
		w.WriteNumber("height", gameMakerSprite.Height);
		w.WriteBoolean("transparent", gameMakerSprite.Transparent);
		w.WriteBoolean("smooth", gameMakerSprite.Smooth);
		w.WriteBoolean("preload", gameMakerSprite.Preload);
		w.WriteNumber("marginLeft", gameMakerSprite.MarginLeft);
		w.WriteNumber("marginRight", gameMakerSprite.MarginRight);
		w.WriteNumber("marginTop", gameMakerSprite.MarginTop);
		w.WriteNumber("marginBottom", gameMakerSprite.MarginBottom);
		w.WriteNumber("originX", gameMakerSprite.OriginX);
		w.WriteNumber("originY", gameMakerSprite.OriginY);
		w.WriteNumber("sepMasks", (int)gameMakerSprite.SepMasks);
		w.WriteNumber("bboxMode", gameMakerSprite.BBoxMode);
		w.WriteNumber("specialOrGMS2PlaybackSpeed", gameMakerSprite.GMS2PlaybackSpeed);
		w.WriteNumber("specialOrGMS2PlaybackSpeedType", (int)gameMakerSprite.GMS2PlaybackSpeedType);
		w.WriteBoolean("isSpecialType", gameMakerSprite.IsSpecialType);
		w.WriteNumber("sVersion", gameMakerSprite.SVersion);
		w.WriteNumber("sSpriteType", (int)gameMakerSprite.SSpriteType);
		w.WriteNumber("spineVersion", gameMakerSprite.SpineVersion);
		if (gameMakerSprite.SpineJSON != null)
		{
			w.WriteString("spineJSON", gameMakerSprite.SpineJSON);
		}
		if (gameMakerSprite.SpineAtlas != null)
		{
			w.WriteString("spineAtlas", gameMakerSprite.SpineAtlas);
		}
		w.WriteNumber("sWFVersion", gameMakerSprite.SWFVersion);
		WriteSpriteNineSliceHash(w, gameMakerSprite);
		WriteSpriteTexturesHash(w, gameMakerSprite, pageIndexMap, frameHashes, shape);
		WriteSpriteCollisionMasksHash(w, gameMakerSprite);
		w.WriteEndObject();
	}

	private static Dictionary<GameMakerEmbeddedTexture, int> BuildPageIndexMap(GameMakerData data)
	{
		Dictionary<GameMakerEmbeddedTexture, int> pageIndexMap = [];
		if (data.EmbeddedTextures != null)
		{
			for (var i = 0; i < data.EmbeddedTextures.Count; i++)
			{
				pageIndexMap[data.EmbeddedTextures[i]] = i;
			}
		}
		return pageIndexMap;
	}

	private static Dictionary<int, HashSet<(ushort, ushort, ushort, ushort)>> CollectRegionsPerPage(GameMakerData data, Dictionary<GameMakerEmbeddedTexture, int> pageIndexMap)
	{
		Dictionary<int, HashSet<(ushort, ushort, ushort, ushort)>> regionsPerPage = [];
		foreach (var sprite in data.Sprites)
		{
			if (sprite?.Textures == null)
			{
				continue;
			}
			foreach (var texture in sprite.Textures)
			{
				var tpi = texture?.Texture;
				if (tpi?.TexturePage != null && pageIndexMap.TryGetValue(tpi.TexturePage, out var pageIdx))
				{
					if (!regionsPerPage.TryGetValue(pageIdx, out var regions))
					{
						regions = regionsPerPage[pageIdx] = [];
					}
					regions.Add((tpi.SourceX, tpi.SourceY, tpi.SourceWidth, tpi.SourceHeight));
				}
			}
		}
		return regionsPerPage;
	}

	private static void WriteSpriteNineSliceHash(Utf8JsonWriter w, GameMakerSprite sprite)
	{
		if (sprite.V3NineSlice != null)
		{
			w.WriteStartObject("nineSlice");
			w.WriteNumber("left", sprite.V3NineSlice.Left);
			w.WriteNumber("top", sprite.V3NineSlice.Top);
			w.WriteNumber("right", sprite.V3NineSlice.Right);
			w.WriteNumber("bottom", sprite.V3NineSlice.Bottom);
			w.WriteBoolean("enabled", sprite.V3NineSlice.Enabled);
			w.WriteStartArray("tileModes");
			var tileModes = sprite.V3NineSlice.TileModes;
			foreach (var itemValue2 in tileModes)
			{
				w.WriteNumberValue((int)itemValue2);
			}
			w.WriteEndArray();
			w.WriteEndObject();
		}
		else
		{
			w.WriteNull("nineSlice");
		}
	}

	private static void WriteSpriteTexturesHash(Utf8JsonWriter w, GameMakerSprite sprite, Dictionary<GameMakerEmbeddedTexture, int> pageIndexMap, ConcurrentDictionary<(int, ushort, ushort, ushort, ushort), string> frameHashes, bool shape)
	{
		w.WriteStartArray("textures");
		if (sprite.Textures != null)
		{
			foreach (var texture2 in sprite.Textures)
			{
				var gameMakerTexturePageItem = texture2?.Texture;
				if (gameMakerTexturePageItem != null)
				{
					w.WriteStartObject();
					var num = (gameMakerTexturePageItem.TexturePage != null && pageIndexMap.TryGetValue(gameMakerTexturePageItem.TexturePage, out var itemValue3)) ? itemValue3 : (-1);
					var itemValue4 = "";
					if (num >= 0)
					{
						frameHashes.TryGetValue((num, gameMakerTexturePageItem.SourceX, gameMakerTexturePageItem.SourceY, gameMakerTexturePageItem.SourceWidth, gameMakerTexturePageItem.SourceHeight), out itemValue4);
					}
					// A frame that moved to another spot or page (a repacked atlas) is the same frame while its pixels match.
					var pixelsKnown = !string.IsNullOrEmpty(itemValue4) && !itemValue4.StartsWith("invalid", StringComparison.Ordinal);
					if (!pixelsKnown && !shape)
					{
						w.WriteNumber("srcX", gameMakerTexturePageItem.SourceX);
						w.WriteNumber("srcY", gameMakerTexturePageItem.SourceY);
						w.WriteNumber("texPage", num);
					}
					w.WriteNumber("srcW", gameMakerTexturePageItem.SourceWidth);
					w.WriteNumber("srcH", gameMakerTexturePageItem.SourceHeight);
					w.WriteNumber("tgtX", gameMakerTexturePageItem.TargetX);
					w.WriteNumber("tgtY", gameMakerTexturePageItem.TargetY);
					w.WriteNumber("tgtW", gameMakerTexturePageItem.TargetWidth);
					w.WriteNumber("tgtH", gameMakerTexturePageItem.TargetHeight);
					w.WriteNumber("bndX", gameMakerTexturePageItem.BoundingWidth);
					w.WriteNumber("bndY", gameMakerTexturePageItem.BoundingHeight);
					if (!shape)
					{
						w.WriteString("frameHash", itemValue4 ?? "");
					}
					w.WriteEndObject();
				}
				else
				{
					w.WriteNullValue();
				}
			}
		}
		w.WriteEndArray();
	}

	private static void WriteSpriteCollisionMasksHash(Utf8JsonWriter w, GameMakerSprite sprite)
	{
		if (sprite.CollisionMasks != null)
		{
			w.WriteNumber("maskCount", sprite.CollisionMasks.Count);
			w.WriteStartArray("masks");
			foreach (var current in sprite.CollisionMasks)
			{
				if (current == null)
				{
					w.WriteNullValue();
				}
				else
				{
					w.WriteStartObject();
					w.WriteNumber("width", current.Width);
					w.WriteNumber("height", current.Height);
					var secondData = current.Data;
					w.WriteNumber("length", (secondData != null) ? secondData.Length : 0);
					w.WriteString("dataHash", (current.Data != null) ? HexHash(current.Data) : "");
					w.WriteEndObject();
				}
			}
			w.WriteEndArray();
		}
	}

	// The pixels are only read, so a page that is already raw is used without a copy.
	private static (int Width, int Height, byte[] Pixels) GetBgraPixels(GMImage image)
	{
		var rawImage = image.ConvertToRawBgra();
		return (rawImage.Width, rawImage.Height, rawImage.GetData());
	}

	// Frame hashes are defined over RGBA bytes, so red and blue are swapped while a row is copied.
	private static void CopyAsRgba(ReadOnlySpan<byte> bgra, Span<byte> rgba)
	{
		var source = MemoryMarshal.Cast<byte, uint>(bgra);
		var target = MemoryMarshal.Cast<byte, uint>(rgba);
		var offset = 0;
		if (Vector.IsHardwareAccelerated)
		{
			var vectorLength = Vector<uint>.Count;
			var vectorEnd = source.Length - source.Length % vectorLength;
			var preserve = new Vector<uint>(0xFF00FF00);
			var blue = new Vector<uint>(0x000000FF);
			var red = new Vector<uint>(0x00FF0000);
			for (; offset < vectorEnd; offset += vectorLength)
			{
				var pixels = new Vector<uint>(source.Slice(offset, vectorLength));
				((pixels & preserve) | ((pixels & blue) << 16) | ((pixels & red) >> 16)).CopyTo(target.Slice(offset, vectorLength));
			}
		}
		for (; offset < source.Length; offset++)
		{
			var pixel = source[offset];
			target[offset] = (pixel & 0xFF00FF00) | ((pixel & 0xFF) << 16) | ((pixel >> 16) & 0xFF);
		}
	}

	private static string HashTextureRegion(GameMakerTexturePageItem tpi, int pageW, int pageH, byte[] allPixels)
	{
		if (tpi.SourceWidth == 0 || tpi.SourceHeight == 0 || tpi.SourceX >= pageW || tpi.SourceY >= pageH || tpi.SourceX + tpi.SourceWidth > pageW || tpi.SourceY + tpi.SourceHeight > pageH)
		{
			return $"invalid:{tpi.SourceX}:{tpi.SourceY}:{tpi.SourceWidth}:{tpi.SourceHeight}:{pageW}:{pageH}";
		}
		TryHashTextureRegionPixels(allPixels, new TextureRegion(-1, pageW, pageH, tpi.SourceX, tpi.SourceY, tpi.SourceWidth, tpi.SourceHeight), out var regionHash);
		return regionHash;
	}

	private readonly record struct TextureRegion(int PageIndex, int PageWidth, int PageHeight, int X, int Y, int Width, int Height);

	private static void TryHashTextureRegionPixels(byte[] allPixels, TextureRegion region, out string hash)
	{
		var (pageIdx, pageW, pageH, srcX, srcY, srcW, srcH) = region;
		var invalidPrefix = (pageIdx >= 0) ? $"invalid:{pageIdx}" : "invalid";
		if (srcW <= 0 || srcH <= 0 || srcX < 0 || srcY < 0 || srcX >= pageW || srcY >= pageH || srcX > pageW - srcW || srcY > pageH - srcH)
		{
			hash = $"{invalidPrefix}:{srcX}:{srcY}:{srcW}:{srcH}:{pageW}:{pageH}:rect";
			return;
		}
		var expectedPixelsLength = pageW * (long)pageH * 4;
		if (allPixels.LongLength < expectedPixelsLength)
		{
			hash = $"{invalidPrefix}:{srcX}:{srcY}:{srcW}:{srcH}:{pageW}:{pageH}:buffer:{allPixels.LongLength}:{expectedPixelsLength}";
			return;
		}
		var regionSizeLong = srcW * (long)srcH * 4;
		if (regionSizeLong > int.MaxValue)
		{
			hash = $"{invalidPrefix}:{srcX}:{srcY}:{srcW}:{srcH}:{pageW}:{pageH}:region-too-large";
			return;
		}
		var rowBytesLong = srcW * 4L;
		if (rowBytesLong > int.MaxValue)
		{
			hash = $"{invalidPrefix}:{srcX}:{srcY}:{srcW}:{srcH}:{pageW}:{pageH}:row-too-large";
			return;
		}
		var rowBytes = (int)rowBytesLong;
		var regionSize = (int)regionSizeLong;
		var buffer = ArrayPool<byte>.Shared.Rent(regionSize);
		try
		{
			var dst = 0;
			for (var y = srcY; y < srcY + srcH; y++)
			{
				var sourceOffsetLong = (y * (long)pageW + srcX) * 4;
				if (sourceOffsetLong < 0 || sourceOffsetLong > allPixels.LongLength - rowBytes)
				{
					hash = $"{invalidPrefix}:{srcX}:{srcY}:{srcW}:{srcH}:{pageW}:{pageH}:offset:{sourceOffsetLong}:{allPixels.LongLength}:{rowBytes}";
					return;
				}
				CopyAsRgba(allPixels.AsSpan((int)sourceOffsetLong, rowBytes), buffer.AsSpan(dst, rowBytes));
				dst += rowBytes;
			}
			hash = HexHash(buffer.AsSpan(0, regionSize));
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(buffer);
		}
	}

	private static Dictionary<string, string> HashBackgrounds(GameMakerData data, Dictionary<GameMakerEmbeddedTexture, int> pageIndexMap, PixelHashes pixels, ContentSink? sink)
	{
		if (data.Backgrounds == null)
		{
			return [];
		}
		var result = new ConcurrentDictionary<GameMakerBackground, string>(ReferenceEqualityComparer.Instance);
		var content = new ConcurrentDictionary<GameMakerBackground, ResourceContent>(ReferenceEqualityComparer.Instance);
		CancellableParallel.ForEach(data.Backgrounds, delegate (GameMakerBackground bg)
		{
			if (bg?.Name?.Content != null)
			{
				result[bg] = JsonHash(w => WriteBackground(w, bg, pageIndexMap, shape: false));
				if (sink is not null)
				{
					content[bg] = PictureContent(JsonHash(w => WriteBackground(w, bg, pageIndexMap, shape: true)), bg.Texture, pixels);
				}
			}
		});
		AddContent(sink, "Backgrounds", data.Backgrounds, content);
		return HashesByName(data.Backgrounds, result);
	}

	// The hash of a background has always named the place of its picture and not its pixels; the content checks compare the pixels.
	private static void WriteBackground(Utf8JsonWriter w, GameMakerBackground bg, Dictionary<GameMakerEmbeddedTexture, int> pageIndexMap, bool shape)
	{
		w.WriteStartObject();
		w.WriteString("name", bg.Name.Content);
		w.WriteBoolean("transparent", bg.Transparent);
		w.WriteBoolean("smooth", bg.Smooth);
		w.WriteBoolean("preload", bg.Preload);
		w.WriteNumber("gmsWidth", bg.GMS2OutputBorderX);
		w.WriteNumber("gmsHeight", bg.GMS2OutputBorderY);
		w.WriteNumber("tileWidth", bg.GMS2TileWidth);
		w.WriteNumber("tileHeight", bg.GMS2TileHeight);
		w.WriteNumber("tileColumns", bg.GMS2TileColumns);
		w.WriteNumber("tileCount", bg.GMS2TileCount);
		w.WriteNumber("frameLength", bg.GMS2FrameLength);
		if (bg.Texture is { } texture)
		{
			WriteTexturePlace(w, texture, pageIndexMap, shape);
		}
		w.WriteEndObject();
	}

	private static void WriteTexturePlace(Utf8JsonWriter w, GameMakerTexturePageItem texture, Dictionary<GameMakerEmbeddedTexture, int> pageIndexMap, bool shape)
	{
		if (!shape)
		{
			w.WriteNumber("texSrcX", texture.SourceX);
			w.WriteNumber("texSrcY", texture.SourceY);
		}
		w.WriteNumber("texSrcW", texture.SourceWidth);
		w.WriteNumber("texSrcH", texture.SourceHeight);
		if (!shape)
		{
			w.WriteNumber("texPage", (texture.TexturePage != null && pageIndexMap.TryGetValue(texture.TexturePage, out var page)) ? page : (-1));
		}
	}

	private static ResourceContent PictureContent(string shape, GameMakerTexturePageItem? tpi, PixelHashes pixels)
	{
		var part = tpi is null ? "" : PicturePart(tpi, pixels.Textures.GetValueOrDefault(tpi), pixels);
		return new ResourceContent(shape, [part], tpi is not null && part.Length == 0 ? ContentKind.Pictures : null);
	}

	private static Dictionary<string, string> HashFonts(GameMakerData data, PixelHashes pixels, ContentSink? sink)
	{
		if (data.Fonts == null)
		{
			return [];
		}
		var textureHashes = pixels.Textures;
		var result = new ConcurrentDictionary<GameMakerFont, string>(ReferenceEqualityComparer.Instance);
		var content = new ConcurrentDictionary<GameMakerFont, ResourceContent>(ReferenceEqualityComparer.Instance);
		CancellableParallel.ForEach(data.Fonts, delegate (GameMakerFont font)
		{
			if (font?.Name?.Content != null)
			{
				result[font] = JsonHash(w => WriteFont(w, font, textureHashes, shape: false));
				if (sink is not null)
				{
					content[font] = PictureContent(JsonHash(w => WriteFont(w, font, textureHashes, shape: true)), font.Texture, pixels);
				}
			}
		});
		AddContent(sink, "Fonts", data.Fonts, content);
		return HashesByName(data.Fonts, result);
	}

	private static void WriteFont(Utf8JsonWriter w, GameMakerFont font, ConcurrentDictionary<GameMakerTexturePageItem, string> textureHashes, bool shape)
	{
		w.WriteStartObject();
		w.WriteString("name", font.Name.Content);
		w.WriteString("displayName", font.DisplayName?.Content ?? "");
		w.WriteBoolean("emSizeIsFloat", font.EmSizeIsFloat);
		w.WriteNumber("emSize", font.EmSize);
		w.WriteBoolean("bold", font.Bold);
		w.WriteBoolean("italic", font.Italic);
		w.WriteNumber("charset", font.Charset);
		w.WriteNumber("antiAliasing", font.AntiAliasing);
		w.WriteNumber("rangeStart", font.RangeStart);
		w.WriteNumber("rangeEnd", font.RangeEnd);
		w.WriteNumber("scaleX", font.ScaleX);
		w.WriteNumber("scaleY", font.ScaleY);
		w.WriteNumber("ascenderOffset", font.AscenderOffset);
		w.WriteNumber("ascender", font.Ascender);
		w.WriteNumber("sdfSpread", font.SDFSpread);
		w.WriteNumber("lineHeight", font.LineHeight);
		w.WriteNumber("glyphCount", font.Glyphs?.Count ?? 0);
		var texture = font.Texture;
		if (texture != null)
		{
			if (!shape)
			{
				w.WriteNumber("texSrcX", texture.SourceX);
				w.WriteNumber("texSrcY", texture.SourceY);
			}
			w.WriteNumber("texSrcW", texture.SourceWidth);
			w.WriteNumber("texSrcH", texture.SourceHeight);
			if (!shape)
			{
				w.WriteString("textureHash", textureHashes.GetValueOrDefault(texture, ""));
			}
		}
		w.WriteStartArray("glyphs");
		if (font.Glyphs != null)
		{
			foreach (var current in font.Glyphs.OrderBy(g => g.Character))
			{
				if (current == null)
				{
					w.WriteNullValue();
				}
				else
				{
					w.WriteStartObject();
					w.WriteNumber("character", current.Character);
					w.WriteNumber("sourceX", current.SourceX);
					w.WriteNumber("sourceY", current.SourceY);
					w.WriteNumber("sourceWidth", current.SourceWidth);
					w.WriteNumber("sourceHeight", current.SourceHeight);
					w.WriteNumber("shift", current.Shift);
					w.WriteNumber("offset", current.Offset);
					w.WriteNumber("unknownAlwaysZero", current.UnknownAlwaysZero);
					w.WriteStartArray("kerning");
					if (current.Kerning != null)
					{
						foreach (var current2 in current.Kerning.OrderBy(k => k.Character))
						{
							w.WriteStartObject();
							w.WriteNumber("character", current2.Character);
							w.WriteNumber("shiftModifier", current2.ShiftModifier);
							w.WriteEndObject();
						}
					}
					w.WriteEndArray();
					w.WriteEndObject();
				}
			}
		}
		w.WriteEndArray();
		w.WriteEndObject();
	}

	private static Dictionary<string, string> HashSounds(GameMakerData data, string? dataFilePath, ContentSink? sink)
	{
		if (data.Sounds == null)
		{
			return [];
		}
		var externalAudioHashes = LoadExternalAudioHashes(data, dataFilePath, sink);
		var dataDir = string.IsNullOrWhiteSpace(dataFilePath) ? null : Path.GetDirectoryName(Path.GetFullPath(dataFilePath));
		var result = new ConcurrentDictionary<GameMakerSound, string>(ReferenceEqualityComparer.Instance);
		var content = new ConcurrentDictionary<GameMakerSound, ResourceContent>(ReferenceEqualityComparer.Instance);
		CancellableParallel.ForEach(data.Sounds, delegate (GameMakerSound snd)
		{
			if (snd?.Name?.Content != null)
			{
				var audioHash = GetSoundAudioHash(snd, externalAudioHashes);
				result[snd] = JsonHash(w => WriteSound(w, snd, audioHash, shape: false));
				if (sink is not null)
				{
					content[snd] = SoundContent(snd, audioHash, JsonHash(w => WriteSound(w, snd, audioHash, shape: true)), dataDir, sink);
				}
			}
		});
		AddContent(sink, "Sounds", data.Sounds, content);
		return HashesByName(data.Sounds, result);
	}

	private static ResourceContent SoundContent(GameMakerSound snd, string audioHash, string shape, string? dataDir, ContentSink sink)
	{
		if (audioHash.Length > 0)
		{
			return new ResourceContent(shape, [audioHash], null);
		}
		// A streamed sound has no entry in the data file or its audio group file, whatever group it belongs to.
		if (snd.AudioID < 0)
		{
			// A streamed sound plays a file next to the data file; one without a file has no audio to compare.
			if (snd.File?.Content is not { Length: > 0 } file)
			{
				return new ResourceContent(shape, [""], null);
			}
			var streamed = dataDir is null ? "" : HashStreamedSound(ResourceAssetUtil.ResolveStreamedSoundPath(dataDir, file), sink);
			return new ResourceContent(shape, [streamed], streamed.Length == 0 ? ContentKind.Audio : null);
		}
		// Audio kept in the data file or in an audio group file that could not be read.
		return new ResourceContent(shape, [""], ContentKind.Audio);
	}

	private static string HashStreamedSound(string? path, ContentSink sink)
	{
		if (path is null)
		{
			return "";
		}
		var stamp = Stamp(path);
		var hash = "";
		if (stamp.Read)
		{
			try
			{
				using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
				hash = Convert.ToHexStringLower(SHA256.HashData(stream));
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				LogService.Log($"Streamed sound {path} could not be read: {ex.Message}");
			}
		}
		sink.Files[stamp.Path] = stamp with { Read = hash.Length > 0 };
		// The game plays the name, or the name with .ogg when only that exists: the other one appearing would change which file plays.
		var other = Stamp(stamp.Size >= 0 && path.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase) && !File.Exists(path[..^4]) ? path[..^4] : path + ".ogg");
		if (other.Size < 0)
		{
			sink.Files.TryAdd(other.Path, other with { Read = true });
		}
		return hash;
	}

	private static void WriteSound(Utf8JsonWriter w, GameMakerSound snd, string audioHash, bool shape)
	{
		w.WriteStartObject();
		w.WriteString("name", snd.Name.Content);
		w.WriteNumber("flags", (uint)snd.Flags);
		w.WriteString("type", snd.Type?.Content ?? "");
		w.WriteString("file", snd.File?.Content ?? "");
		w.WriteNumber("effects", snd.Effects);
		w.WriteNumber("volume", snd.Volume);
		w.WriteBoolean("preload", snd.Preload);
		w.WriteNumber("pitch", snd.Pitch);
		w.WriteString("audioGroup", snd.AudioGroup?.Name?.Content ?? "");
		w.WriteNumber("groupID", snd.GroupID);
		w.WriteNumber("audioLength", snd.AudioLength);
		// An embedded audio slot moves when sounds are added or removed, so it only matters when the audio cannot be hashed.
		// An entry of an external group file is what the game plays: a mod that renumbers its group files changes the sound.
		if (shape ? snd.GroupID > 0 : audioHash.Length == 0 || snd.GroupID > 0)
		{
			w.WriteNumber("audioID", snd.AudioID);
		}
		if (!shape)
		{
			w.WriteString("audioHash", audioHash);
		}
		w.WriteEndObject();
	}

	private static string GetSoundAudioHash(GameMakerSound sound, Dictionary<int, Dictionary<int, string>> externalAudioHashes)
	{
		// Hashing every sound must not keep every one of them in memory.
		if (sound.AudioFile?.ReadDataWithoutKeeping() is { } data)
		{
			return HexHash(data);
		}
		if (sound.GroupID > 0 && sound.AudioID >= 0 && externalAudioHashes.TryGetValue(sound.GroupID, out var groupHashes) && groupHashes.TryGetValue(sound.AudioID, out var hash))
		{
			return hash;
		}
		return "";
	}

	private static Dictionary<int, Dictionary<int, string>> LoadExternalAudioHashes(GameMakerData data, string? dataFilePath, ContentSink? sink)
	{
		if (data.Sounds == null || string.IsNullOrWhiteSpace(dataFilePath))
		{
			return [];
		}
		var dataDir = Path.GetDirectoryName(dataFilePath);
		if (string.IsNullOrWhiteSpace(dataDir))
		{
			return [];
		}
		int[] array = [.. (from sound in data.Sounds
					   where sound != null && sound.GroupID > 0 && sound.AudioID >= 0
					   select sound.GroupID).Distinct()];
		Dictionary<int, Dictionary<int, string>> result = [];
		var array2 = array;
		foreach (var groupId in array2)
		{
			var audioGroupPath = ResourceAssetUtil.ResolveAudioGroupPath(data, dataDir, groupId);
			var stamp = audioGroupPath is null || sink is null ? null : Stamp(audioGroupPath);
			if (stamp is not null && sink is not null)
			{
				sink.Files[stamp.Path] = stamp with { Read = false };
			}
			if (audioGroupPath == null || !File.Exists(audioGroupPath))
			{
				continue;
			}
			try
			{
				using var stream = new FileStream(audioGroupPath, FileMode.Open, FileAccess.Read, FileShare.Read);
				using var audioGroupData = GameMakerIO.Read(stream);
				if (audioGroupData.EmbeddedAudio == null)
				{
					continue;
				}
				Dictionary<int, string> hashes = [];
				foreach (var (i, audio) in audioGroupData.EmbeddedAudio.Index())
				{
					if (audio?.ReadDataWithoutKeeping() is { } bytes)
					{
						hashes[i] = HexHash(bytes);
					}
				}
				if (hashes.Count > 0)
				{
					result[groupId] = hashes;
				}
				if (stamp is not null && sink is not null)
				{
					sink.Files[stamp.Path] = stamp;
				}
			}
			catch (Exception ex) when (!GameMakerIO.IsOutOfMemory(ex)) // a missing hash would pass for a changed sound
			{
				LogService.Log($"Audio group {groupId} hashing skipped: {ex.Message}");
			}
		}
		return result;
	}

	private static Dictionary<string, string> HashOptions(GameMakerData data)
	{
		if (data.Options == null)
		{
			return [];
		}
		return new Dictionary<string, string>
		{
			["Options"] = JsonHash(delegate (Utf8JsonWriter w)
		{
			WriteOptionsJson(w, data);
		})
		};
	}

	private static Dictionary<string, string> HashGlobalScripts(GameMakerData data)
	{
		return new Dictionary<string, string>
		{
			["GlobalScripts"] = JsonHash(delegate (Utf8JsonWriter w)
		{
			WriteGlobalScriptsJson(w, data);
		})
		};
	}

	private static Dictionary<string, string> HashScripts(GameMakerData data)
	{
		if (data.Scripts == null)
		{
			return [];
		}
		var source = BuildUniqueResourceKeys([.. from script in data.Scripts
																				   where script?.Name?.Content != null
																				   select script], script => script.Name.Content);
		var result = new ConcurrentDictionary<string, string>();
		CancellableParallel.ForEach<(GameMakerScript, string)>(source, delegate ((GameMakerScript Item, string Key) entry)
		{
			var (script, _) = entry;
			result[entry.Key] = JsonHash(delegate (Utf8JsonWriter w)
			{
				w.WriteStartObject();
				w.WriteString("name", script.Name.Content);
				w.WriteString("code", script.Code?.Name?.Content ?? "");
				w.WriteBoolean("isConstructor", script.IsConstructor);
				w.WriteEndObject();
			});
		});
		return new Dictionary<string, string>(result);
	}

	internal static List<(T Item, string Key)> BuildUniqueResourceKeys<T>(List<T> items, Func<T, string> getName)
	{
		var used = new Dictionary<string, int>(StringComparer.Ordinal);
		var result = new List<(T, string)>(items.Count);
		foreach (var item in items)
		{
			var baseName = getName(item);
			if (!used.TryGetValue(baseName, out var count))
			{
				used[baseName] = 1;
				result.Add((item, baseName));
				continue;
			}
			string uniqueName;
			do
			{
				count++;
				uniqueName = $"{baseName}__{count}";
			}
			while (used.ContainsKey(uniqueName));
			used[baseName] = count;
			used[uniqueName] = 1;
			result.Add((item, uniqueName));
		}
		return result;
	}

	private static Dictionary<string, string> HashEmbeddedImages(GameMakerData data)
	{
		if (data.EmbeddedImages == null)
		{
			return [];
		}
		var texturePageItemIndices = new Dictionary<GameMakerTexturePageItem, int>(ReferenceEqualityComparer.Instance);
		if (data.TexturePageItems != null)
		{
			for (var i = 0; i < data.TexturePageItems.Count; i++)
			{
				var texturePageItem = data.TexturePageItems[i];
				if (texturePageItem != null)
				{
					texturePageItemIndices.TryAdd(texturePageItem, i);
				}
			}
		}
		var result = new ConcurrentDictionary<GameMakerEmbeddedImage, string>(ReferenceEqualityComparer.Instance);
		CancellableParallel.ForEach(data.EmbeddedImages, delegate (GameMakerEmbeddedImage image)
		{
			if (image?.Name?.Content != null)
			{
				result[image] = JsonHash(delegate (Utf8JsonWriter w)
				{
					w.WriteStartObject();
					w.WriteString("name", image.Name.Content);
					WriteTexturePageItemRef(w, texturePageItemIndices, image.TextureEntry);
					w.WriteEndObject();
				});
			}
		});
		return HashesByName(data.EmbeddedImages, result);
	}

	private static void WriteTexturePageItemRef(Utf8JsonWriter w, Dictionary<GameMakerTexturePageItem, int> texturePageItemIndices, GameMakerTexturePageItem? tpi)
	{
		w.WriteNumber("texturePageItemIndex", (tpi != null && texturePageItemIndices.TryGetValue(tpi, out var index)) ? index : (-1));
		if (tpi != null)
		{
			w.WriteString("texturePageItemName", tpi.Name?.Content ?? "");
			w.WriteNumber("sourceX", tpi.SourceX);
			w.WriteNumber("sourceY", tpi.SourceY);
			w.WriteNumber("sourceWidth", tpi.SourceWidth);
			w.WriteNumber("sourceHeight", tpi.SourceHeight);
			w.WriteNumber("targetX", tpi.TargetX);
			w.WriteNumber("targetY", tpi.TargetY);
			w.WriteNumber("targetWidth", tpi.TargetWidth);
			w.WriteNumber("targetHeight", tpi.TargetHeight);
			w.WriteNumber("boundingWidth", tpi.BoundingWidth);
			w.WriteNumber("boundingHeight", tpi.BoundingHeight);
		}
	}

	private static void WriteOptionsJson(Utf8JsonWriter w, GameMakerData data)
	{
		var options = data.Options;
		w.WriteStartObject();
		if (options == null)
		{
			w.WriteEndObject();
			return;
		}
		w.WriteBoolean("newFormat", options.NewFormat);
		w.WriteNumber("shaderExtensionFlag", options.ShaderExtensionFlag);
		w.WriteNumber("shaderExtensionVersion", options.ShaderExtensionVersion);
		w.WriteNumber("info", (ulong)options.Info);
		w.WriteNumber("scale", options.Scale);
		w.WriteNumber("windowColor", options.WindowColor);
		w.WriteNumber("colorDepth", options.ColorDepth);
		w.WriteNumber("resolution", options.Resolution);
		w.WriteNumber("frequency", options.Frequency);
		w.WriteNumber("vertexSync", options.VertexSync);
		w.WriteNumber("priority", options.Priority);
		w.WriteNumber("loadAlpha", options.LoadAlpha);
		w.WriteStartArray("constants");
		if (options.Constants != null)
		{
			foreach (var constant in options.Constants)
			{
				w.WriteStartObject();
				w.WriteString("name", constant?.Name?.Content ?? "");
				w.WriteString("value", constant?.Value?.Content ?? "");
				w.WriteEndObject();
			}
		}
		w.WriteEndArray();
		w.WriteEndObject();
	}

	private static void WriteGlobalScriptsJson(Utf8JsonWriter w, GameMakerData data)
	{
		w.WriteStartObject();
		WriteCodeRefArray(w, "globalInitScripts", data.GlobalInitScripts);
		WriteCodeRefArray(w, "gameEndScripts", data.GameEndScripts);
		w.WriteEndObject();
	}

	private static void WriteCodeRefArray(Utf8JsonWriter w, string propertyName, IList<GameMakerGlobalInit>? scripts)
	{
		w.WriteStartArray(propertyName);
		if (scripts != null)
		{
			foreach (var script2 in scripts)
			{
				w.WriteStringValue(script2?.Code?.Name?.Content ?? "");
			}
		}
		w.WriteEndArray();
	}

	private static Dictionary<string, string> HashAnimationCurves(GameMakerData data)
	{
		if (data.AnimationCurves == null)
		{
			return [];
		}
		var result = new ConcurrentDictionary<GameMakerAnimationCurve, string>(ReferenceEqualityComparer.Instance);
		CancellableParallel.ForEach(data.AnimationCurves, delegate (GameMakerAnimationCurve curve)
		{
			if (curve?.Name?.Content != null)
			{
				var value = JsonHash(delegate (Utf8JsonWriter w)
				{
					w.WriteStartObject();
					WriteAnimationCurveJson(w, data, curve);
					w.WriteEndObject();
				});
				result[curve] = value;
			}
		});
		return HashesByName(data.AnimationCurves, result);
	}

	private static Dictionary<string, string> HashSequences(GameMakerData data)
	{
		if (data.Sequences == null)
		{
			return [];
		}
		var result = new Dictionary<GameMakerSequence, string>(ReferenceEqualityComparer.Instance);
		var tempRoot = Path.Combine(TempRoot.Path, "g3mlib_seq_hash", Guid.NewGuid().ToString("N"));
		try
		{
			var context = ResourceAssetUtil.CreateProjectContext(data, tempRoot);
			foreach (var sequence in data.Sequences)
			{
				if (sequence?.Name?.Content != null)
				{
					var serializable = sequence.GenerateSerializableProjectAsset(context);
					result[sequence] = CanonicalJsonHash(serializable);
				}
			}
		}
		finally
		{
			try
			{
				Directory.Delete(tempRoot, recursive: true);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				LogService.Warning("Could not delete temporary sequence hash directory '" + tempRoot + "': " + ex.Message);
			}
		}
		return HashesByName(data.Sequences, result);
	}

	private static Dictionary<string, string> HashParticleSystems(GameMakerData data)
	{
		if (data.ParticleSystems == null)
		{
			return [];
		}
		var result = new ConcurrentDictionary<GameMakerParticleSystem, string>(ReferenceEqualityComparer.Instance);
		CancellableParallel.ForEach(data.ParticleSystems, delegate (GameMakerParticleSystem ps)
		{
			if (ps?.Name?.Content != null)
			{
				result[ps] = JsonHash(delegate (Utf8JsonWriter w)
				{
					w.WriteStartObject();
					w.WriteString("name", ps.Name.Content);
					w.WriteNumber("originX", ps.OriginX);
					w.WriteNumber("originY", ps.OriginY);
					w.WriteNumber("drawOrder", (int)ps.DrawOrder);
					w.WriteBoolean("globalSpaceParticles", ps.GlobalSpaceParticles);
					w.WriteStartArray("emitters");
					foreach (var item in ps.Emitters ?? [])
					{
						w.WriteStringValue(item?.Resource?.Name?.Content ?? "");
					}
					w.WriteEndArray();
					w.WriteEndObject();
				});
			}
		});
		return HashesByName(data.ParticleSystems, result);
	}

	private static Dictionary<string, string> HashParticleSystemEmitters(GameMakerData data)
	{
		if (data.ParticleSystemEmitters == null)
		{
			return [];
		}
		var result = new ConcurrentDictionary<GameMakerParticleSystemEmitter, string>(ReferenceEqualityComparer.Instance);
		CancellableParallel.ForEach(data.ParticleSystemEmitters, delegate (GameMakerParticleSystemEmitter e)
		{
			if (e?.Name?.Content != null)
			{
				result[e] = JsonHash(delegate (Utf8JsonWriter w)
				{
					w.WriteStartObject();
					w.WriteString("name", e.Name.Content);
					w.WriteString("sprite", e.Sprite?.Name?.Content ?? "");
					w.WriteString("spawnOnDeath", e.SpawnOnDeath?.Name?.Content ?? "");
					w.WriteString("spawnOnUpdate", e.SpawnOnUpdate?.Name?.Content ?? "");
					foreach (var current in typeof(GameMakerParticleSystemEmitter).GetProperties().OrderBy(p => p.Name, StringComparer.Ordinal))
					{
						if (current.CanRead && current.CanWrite)
						{
							var flag = current.Name switch
							{
								"SizeIncrease" or "SpawnOnDeath" or "SizeMax" or "SizeMin" or "Name" or "Sprite" or "SpawnOnUpdate" or "SizeWiggle" => true,
								_ => false,
							};
							if (!flag)
							{
								var type = Nullable.GetUnderlyingType(current.PropertyType) ?? current.PropertyType;
								if (type.IsEnum)
								{
									w.WriteNumber(current.Name, Convert.ToInt32(current.GetValue(e), CultureInfo.InvariantCulture));
								}
								else if (type == typeof(bool))
								{
									w.WriteBoolean(current.Name, (bool)(current.GetValue(e) ?? false));
								}
								else if (type == typeof(int))
								{
									w.WriteNumber(current.Name, (int)(current.GetValue(e) ?? 0));
								}
								else if (type == typeof(uint))
								{
									w.WriteNumber(current.Name, (uint)(current.GetValue(e) ?? 0u));
								}
								else if (type == typeof(float))
								{
									w.WriteNumber(current.Name, (float)(current.GetValue(e) ?? 0f));
								}
							}
						}
					}
					w.WriteEndObject();
				});
			}
		});
		return HashesByName(data.ParticleSystemEmitters, result);
	}

	private static void WriteAnimationCurveJson(Utf8JsonWriter w, GameMakerData data, GameMakerAnimationCurve curve)
	{
		w.WriteString("name", curve.Name?.Content ?? "");
		w.WriteNumber("graphType", (uint)curve.GraphType);
		w.WriteStartArray("channels");
		if (curve.Channels != null)
		{
			foreach (var channel in curve.Channels)
			{
				if (channel == null)
				{
					continue;
				}
				w.WriteStartObject();
				w.WriteString("name", channel.Name?.Content ?? "");
				w.WriteNumber("curve", (uint)channel.Curve);
				w.WriteNumber("iterations", channel.Iterations);
				w.WriteStartArray("points");
				if (channel.Points != null)
				{
					foreach (var point in channel.Points)
					{
						if (point != null)
						{
							w.WriteStartObject();
							w.WriteNumber("x", point.X);
							w.WriteNumber("value", point.Value);
							if (data.IsVersionAtLeast(2u, 3u, 1u))
							{
								w.WriteNumber("bezierX0", point.BezierX0);
								w.WriteNumber("bezierY0", point.BezierY0);
								w.WriteNumber("bezierX1", point.BezierX1);
								w.WriteNumber("bezierY1", point.BezierY1);
							}
							w.WriteEndObject();
						}
					}
				}
				w.WriteEndArray();
				w.WriteEndObject();
			}
		}
		w.WriteEndArray();
	}

	private static Dictionary<string, string> HashPaths(GameMakerData data)
	{
		if (data.Paths == null)
		{
			return [];
		}
		var result = new ConcurrentDictionary<GameMakerPath, string>(ReferenceEqualityComparer.Instance);
		CancellableParallel.ForEach(data.Paths, delegate (GameMakerPath path)
		{
			if (path?.Name?.Content != null)
			{
				var value = JsonHash(delegate (Utf8JsonWriter w)
				{
					w.WriteStartObject();
					w.WriteString("name", path.Name.Content);
					w.WriteBoolean("isSmooth", path.IsSmooth);
					w.WriteBoolean("isClosed", path.IsClosed);
					w.WriteNumber("precision", path.Precision);
					w.WriteNumber("pointCount", path.Points?.Count ?? 0);
					w.WriteStartArray("points");
					if (path.Points != null)
					{
						foreach (var current in path.Points)
						{
							w.WriteStartObject();
							w.WriteNumber("x", current.X);
							w.WriteNumber("y", current.Y);
							w.WriteNumber("speed", current.Speed);
							w.WriteEndObject();
						}
					}
					w.WriteEndArray();
					w.WriteEndObject();
				});
				result[path] = value;
			}
		});
		return HashesByName(data.Paths, result);
	}

	// What the hash of a background leaves out, for each tileset; not a resource type
	private static Dictionary<string, string> HashTilesetProperties(GameMakerData data)
	{
		Dictionary<GameMakerBackground, string> result = new(ReferenceEqualityComparer.Instance);
		foreach (var tileset in data.Backgrounds ?? [])
		{
			if (tileset?.Name?.Content != null)
			{
				result[tileset] = JsonHash(w =>
				{
					w.WriteStartObject();
					WriteTileProperties(w, tileset);
					w.WriteEndObject();
				});
			}
		}
		return HashesByName(data.Backgrounds ?? [], result);
	}

	private static void WriteTileProperties(Utf8JsonWriter w, GameMakerBackground tileset)
	{
		w.WriteNumber("unknownAlways2", tileset.GMS2UnknownAlways2);
		w.WriteNumber("separationX", tileset.GMS2TileSeparationX);
		w.WriteNumber("separationY", tileset.GMS2TileSeparationY);
		w.WriteNumber("itemsPerTile", tileset.GMS2ItemsPerTileCount);
		w.WriteStartArray("tileIds");
		foreach (var id in tileset.GMS2TileIds ?? [])
		{
			w.WriteNumberValue(id.ID);
		}
		w.WriteEndArray();
	}

	private static Dictionary<string, string> HashTilesets(GameMakerData data, Dictionary<GameMakerEmbeddedTexture, int> pageIndexMap, PixelHashes pixels, ContentSink? sink)
	{
		if (data.Backgrounds == null)
		{
			return [];
		}
		List<GameMakerBackground> tilesets = [.. data.Backgrounds.Where(bg => bg != null && bg.Name?.Content != null && bg.GMS2TileWidth != 0 && bg.GMS2TileHeight != 0).OrderBy(t => t.Name.Content)];
		if (tilesets.Count == 0)
		{
			return [];
		}
		if (sink is not null)
		{
			var parts = tilesets.Select(t => PictureContent("", t.Texture, pixels)).ToList();
			sink.Content["Tilesets"] = new(StringComparer.Ordinal)
			{
				["Tilesets"] = new ResourceContent(JsonHash(w => WriteTilesets(w, tilesets, pageIndexMap, shape: true)), [.. parts.SelectMany(c => c.Parts)], parts.Any(c => c.Unread is not null) ? ContentKind.Pictures : null)
			};
		}
		return new Dictionary<string, string> { ["Tilesets"] = JsonHash(w => WriteTilesets(w, tilesets, pageIndexMap, shape: false)) };
	}

	private static void WriteTilesets(Utf8JsonWriter w, List<GameMakerBackground> tilesets, Dictionary<GameMakerEmbeddedTexture, int> pageIndexMap, bool shape)
	{
		w.WriteStartArray();
		foreach (var current in tilesets)
		{
			w.WriteStartObject();
			w.WriteString("name", current.Name.Content);
			w.WriteNumber("tileWidth", current.GMS2TileWidth);
			w.WriteNumber("tileHeight", current.GMS2TileHeight);
			w.WriteNumber("tileColumns", current.GMS2TileColumns);
			w.WriteNumber("tileCount", current.GMS2TileCount);
			w.WriteNumber("outputBorderX", current.GMS2OutputBorderX);
			w.WriteNumber("outputBorderY", current.GMS2OutputBorderY);
			w.WriteNumber("frameLength", current.GMS2FrameLength);
			w.WriteBoolean("transparent", current.Transparent);
			w.WriteBoolean("smooth", current.Smooth);
			w.WriteBoolean("preload", current.Preload);
			WriteTileProperties(w, current);
			if (current.Texture is { } texture)
			{
				WriteTexturePlace(w, texture, pageIndexMap, shape);
			}
			w.WriteEndObject();
		}
		w.WriteEndArray();
	}

	private static Dictionary<string, string> HashShaders(GameMakerData data)
	{
		if (data.Shaders == null)
		{
			return [];
		}
		var result = new ConcurrentDictionary<GameMakerShader, string>(ReferenceEqualityComparer.Instance);
		CancellableParallel.ForEach(data.Shaders, delegate (GameMakerShader shader)
		{
			if (shader?.Name?.Content != null)
			{
				var value = JsonHash(delegate (Utf8JsonWriter w)
				{
					w.WriteStartObject();
					w.WriteString("name", shader.Name.Content);
					w.WriteString("type", shader.Type.ToString());
					w.WriteString("glslES_Vertex", shader.GLSL_ES_Vertex?.Content ?? "");
					w.WriteString("glslES_Fragment", shader.GLSL_ES_Fragment?.Content ?? "");
					w.WriteString("glsl_Vertex", shader.GLSL_Vertex?.Content ?? "");
					w.WriteString("glsl_Fragment", shader.GLSL_Fragment?.Content ?? "");
					w.WriteString("hlsl9_Vertex", shader.HLSL9_Vertex?.Content ?? "");
					w.WriteString("hlsl9_Fragment", shader.HLSL9_Fragment?.Content ?? "");
					w.WriteEndObject();
				});
				result[shader] = value;
			}
		});
		return HashesByName(data.Shaders, result);
	}

	private static Dictionary<string, string> HashTimelines(GameMakerData data)
	{
		if (data.Timelines == null)
		{
			return [];
		}
		var result = new ConcurrentDictionary<GameMakerTimeline, string>(ReferenceEqualityComparer.Instance);
		CancellableParallel.ForEach(data.Timelines, delegate (GameMakerTimeline tl)
		{
			if (tl?.Name?.Content != null)
			{
				var value = JsonHash(delegate (Utf8JsonWriter w)
				{
					w.WriteStartObject();
					w.WriteString("name", tl.Name.Content);
					w.WriteStartArray("moments");
					if (tl.Moments != null)
					{
						foreach (var current in tl.Moments)
						{
							w.WriteStartObject();
							w.WriteNumber("step", current.Step);
							w.WriteStartArray("actions");
							if (current.Event != null)
							{
								foreach (var item in current.Event)
								{
									w.WriteStringValue(item?.CodeId?.Name?.Content ?? "");
								}
							}
							w.WriteEndArray();
							w.WriteEndObject();
						}
					}
					w.WriteEndArray();
					w.WriteEndObject();
				});
				result[tl] = value;
			}
		});
		return HashesByName(data.Timelines, result);
	}

	private static Dictionary<string, string> HashGameObjects(GameMakerData data)
	{
		if (data.GameObjects == null)
		{
			return [];
		}
		var result = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var group in (from item in data.GameObjects.Select((obj, index) => (obj, index))
							   where item.obj?.Name?.Content != null
							   select item).GroupBy<(GameMakerGameObject, int), string>(((GameMakerGameObject obj, int index) item) => item.obj.Name.Content, StringComparer.Ordinal))
		{
			var hash = JsonHash(delegate (Utf8JsonWriter w)
			{
				w.WriteStartArray();
				foreach (var (gameMakerGameObject, _) in group.OrderBy(((GameMakerGameObject obj, int index) item) => item.index))
				{
					w.WriteStartObject();
					w.WriteString("name", gameMakerGameObject.Name.Content);
					w.WriteString("spriteName", gameMakerGameObject.Sprite?.Name?.Content ?? "");
					w.WriteBoolean("visible", gameMakerGameObject.Visible);
					w.WriteBoolean("managed", gameMakerGameObject.Managed);
					w.WriteBoolean("solid", gameMakerGameObject.Solid);
					w.WriteNumber("depth", gameMakerGameObject.Depth);
					w.WriteBoolean("persistent", gameMakerGameObject.Persistent);
					w.WriteString("parentName", gameMakerGameObject.ParentId?.Name?.Content ?? "");
					w.WriteString("maskSpriteName", gameMakerGameObject.TextureMaskId?.Name?.Content ?? "");
					w.WriteBoolean("usesPhysics", gameMakerGameObject.UsesPhysics);
					w.WriteBoolean("isSensor", gameMakerGameObject.IsSensor);
					w.WriteNumber("collisionShape", (int)gameMakerGameObject.CollisionShape);
					w.WriteNumber("density", gameMakerGameObject.Density);
					w.WriteNumber("restitution", gameMakerGameObject.Restitution);
					w.WriteNumber("group", gameMakerGameObject.Group);
					w.WriteNumber("linearDamping", gameMakerGameObject.LinearDamping);
					w.WriteNumber("angularDamping", gameMakerGameObject.AngularDamping);
					w.WriteNumber("friction", gameMakerGameObject.Friction);
					w.WriteBoolean("awake", gameMakerGameObject.Awake);
					w.WriteBoolean("kinematic", gameMakerGameObject.Kinematic);
					w.WriteStartArray("events");
					for (var num = 0; num < gameMakerGameObject.Events.Count; num++)
					{
						foreach (var current in gameMakerGameObject.Events[num])
						{
							w.WriteStartObject();
							w.WriteNumber("type", num);
							w.WriteNumber("subtype", current.EventSubtype);
							w.WriteStartArray("actions");
							foreach (var current2 in current.Actions)
							{
								w.WriteStringValue(current2.CodeId?.Name?.Content ?? "");
							}
							w.WriteEndArray();
							w.WriteEndObject();
						}
					}
					w.WriteEndArray();
					w.WriteEndObject();
				}
				w.WriteEndArray();
			});
			result[group.Key] = hash;
		}
		return result;
	}

	private static Dictionary<string, string> HashRooms(GameMakerData data)
	{
		if (data.Rooms == null)
		{
			return [];
		}
		var result = new ConcurrentDictionary<GameMakerRoom, string>(ReferenceEqualityComparer.Instance);
		CancellableParallel.ForEach(data.Rooms, delegate (GameMakerRoom room)
		{
			if (room?.Name?.Content != null)
			{
				// Hash the exported room JSON so every field a patch carries also counts as a change.
				var value = JsonHash(w => ResourceExportService.WriteRoomJson(data, room, w));
				result[room] = value;
			}
		});
		return HashesByName(data.Rooms, result);
	}

	private static Dictionary<string, string> HashCodeEntries(GameMakerData data)
	{
		if (data.Code == null)
		{
			return [];
		}
		var topLevel = new List<GameMakerCode>(data.Code.Count);
		foreach (var c in data.Code)
		{
			if (c != null && c.Name?.Content != null && c.ParentEntry == null)
			{
				topLevel.Add(c);
			}
		}
		var result = new Dictionary<string, string>(topLevel.Count, StringComparer.Ordinal);
		var localsByName = data.CodeLocals?.Where(locals => locals?.Name?.Content != null).GroupBy(locals => locals.Name.Content, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
		var perName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
		var entryHashes = new string[topLevel.Count];
		CancellableParallel.For(0, topLevel.Count, index => entryHashes[index] = HashCodeEntry(topLevel[index], data.Variables, localsByName));
		foreach (var (index, entry) in topLevel.Index())
		{
			if (!perName.TryGetValue(entry.Name.Content, out var hashes))
			{
				hashes = [];
				perName[entry.Name.Content] = hashes;
			}
			hashes.Add(entryHashes[index]);
		}
		foreach (var (name, hashes3) in perName)
		{
			using var ms3 = new MemoryStream();
			using var bw2 = new BinaryWriter(ms3);
			bw2.Write(hashes3.Count);
			foreach (var hash in hashes3)
			{
				bw2.Write(hash);
			}
			bw2.Flush();
			result[name] = HexHash(ms3.GetBuffer().AsSpan(0, (int)ms3.Length));
		}
		return result;
	}

	// The string table index after push.s text only says where the string sits, so a string table that
	// another compiler ordered differently does not make the code differ
	[GeneratedRegex("\"@\\d+$", RegexOptions.Multiline)]
	internal static partial Regex StringIndexSuffixRegex();

	private static string RootCountsLine(GameMakerCode entry) =>
		string.Create(CultureInfo.InvariantCulture, $"; root locals={entry.LocalsCount} argc={entry.ArgumentsCount} weird={(entry.WeirdLocalFlag ? 1 : 0)}\n");

	private static string HashCodeEntry(GameMakerCode entry, IList<GameMakerVariable> variables, Dictionary<string, GameMakerCodeLocals>? localsByName)
	{
		try
		{
			using var stream = new MemoryStream();
			GameMakerCodeLocals? entryLocals = null;
			localsByName?.TryGetValue(entry.Name.Content, out entryLocals);
			// The disassembly carries the counts of child entries only, so the root entry's counts go first, as in patch assembly
			var bytes = Encoding.UTF8.GetBytes(RootCountsLine(entry) + StringIndexSuffixRegex().Replace(entry.Disassemble(variables, entryLocals), "\""));
			stream.Write(bytes, 0, bytes.Length);
			foreach (var child in entry.ChildEntries)
			{
				if (child?.Name?.Content == null)
				{
					continue;
				}
				try
				{
					stream.WriteByte(0);
					GameMakerCodeLocals? childLocals = null;
					localsByName?.TryGetValue(child.Name.Content, out childLocals);
					var childBytes = Encoding.UTF8.GetBytes(StringIndexSuffixRegex().Replace(child.Disassemble(variables, childLocals), "\""));
					stream.Write(childBytes, 0, childBytes.Length);
				}
				catch (Exception ex)
				{
					LogService.Log($"Child code hashing skipped for {child.Name.Content}: {ex.Message}");
				}
			}
			return HexHash(stream.GetBuffer().AsSpan(0, (int)stream.Length));
		}
		catch
		{
			using var stream = new MemoryStream();
			using var writer = new BinaryWriter(stream);
			writer.Write(RootCountsLine(entry));
			writer.Write(entry.Length);
			writer.Write(entry.Instructions.Count);
			foreach (var instruction in entry.Instructions)
			{
				writer.Write((byte)instruction.Kind);
				writer.Write((byte)instruction.Type1);
				writer.Write((byte)instruction.Type2);
			}
			writer.Flush();
			return HexHash(stream.GetBuffer().AsSpan(0, (int)stream.Length));
		}
	}

	private static Dictionary<string, string> HashExtensions(GameMakerData data)
	{
		if (data.Extensions == null)
		{
			return [];
		}
		var result = new ConcurrentDictionary<GameMakerExtension, string>(ReferenceEqualityComparer.Instance);
		CancellableParallel.ForEach(data.Extensions, delegate (GameMakerExtension ext)
		{
			if (ext?.Name?.Content != null)
			{
				var value = JsonHash(delegate (Utf8JsonWriter w)
				{
					w.WriteStartObject();
					w.WriteString("name", ext.Name.Content);
					w.WriteString("className", ext.ClassName?.Content ?? "");
					w.WriteString("folderName", ext.FolderName?.Content ?? "");
					w.WriteString("version", ext.Version?.Content ?? "");
					w.WriteStartArray("files");
					if (ext.Files != null)
					{
						foreach (var current in ext.Files)
						{
							w.WriteStartObject();
							w.WriteString("filename", current?.Filename?.Content ?? "");
							w.WriteString("cleanupScript", current?.CleanupScript?.Content ?? "");
							w.WriteString("initScript", current?.InitScript?.Content ?? "");
							w.WriteNumber("kind", (int)(current?.Kind ?? 0u));
							w.WriteStartArray("functions");
							if (current?.Functions != null)
							{
								foreach (var current2 in current.Functions)
								{
									w.WriteStartObject();
									w.WriteString("name", current2?.Name?.Content ?? "");
									w.WriteString("extName", current2?.ExtName?.Content ?? "");
									w.WriteNumber("id", (int)(current2?.ID ?? 0));
									w.WriteNumber("kind", (int)(current2?.Kind ?? 0));
									w.WriteNumber("retType", (int)(current2?.RetType ?? 0u));
									w.WriteStartArray("arguments");
									if (current2?.Arguments != null)
									{
										foreach (var current3 in current2.Arguments)
										{
											w.WriteStartObject();
											w.WriteNumber("type", (int)(current3?.Type ?? 0u));
											w.WriteEndObject();
										}
									}
									w.WriteEndArray();
									w.WriteEndObject();
								}
							}
							w.WriteEndArray();
							w.WriteEndObject();
						}
					}
					w.WriteEndArray();
					w.WriteStartArray("options");
					if (ext.Options != null)
					{
						foreach (var current4 in ext.Options)
						{
							w.WriteStartObject();
							w.WriteString("name", current4?.Name?.Content ?? "");
							w.WriteString("value", current4?.Value?.Content ?? "");
							w.WriteNumber("kind", (int)(current4?.Kind ?? GameMakerExtensionOption.OptionKind.Boolean));
							w.WriteEndObject();
						}
					}
					w.WriteEndArray();
					w.WriteEndObject();
				});
				result[ext] = value;
			}
		});
		return HashesByName(data.Extensions, result);
	}
}
