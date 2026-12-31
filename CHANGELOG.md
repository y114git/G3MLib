# Changelog

## [1.2.1] - 2026-12-31

### Fixed

- Patches that add creation code to rooms or instances could fail to apply in games without a code locals table.

## [1.2.0] - 2026-12-31

### Added

- G3MLib runs on Android 8 and newer (`net10.0-android`) with the same features as on desktop: data files, compares, patches, merges, scripts, pictures and xdelta patches. Xdelta patches that use FGK compression are refused there.
- A compare lists resources it could not compare under "Not compared", with the reason and the files next to each data file that are missing or could not be read, and says what to do. They are not counted as changes. `DiffResult` gives their count and the warnings.
- `PatchCreateResult.Warnings` lists what a new patch could not carry or check, with what to do about it.
- `XDeltaService` takes a cancellation token when it creates, applies or runs xdelta.
- `CodeImportGroup.RelinkScriptCalls` and `CompileGroup.RelinkScriptCalls` turn off the linking of earlier calls to a new global function, for a tool that undoes an import by itself.
- `G3MLib.Packages` adds `ArchivePaths`, `ZipRewrite`, `ApkPackage`, and `KeyPasswordException` for reading paths inside archives (`.zip`, `.apk`, `.apkm`, `.apks`, `.xapk`, `.jar`, `.7z`, `.rar`, `.tar`, `.tar.gz`, `.tar.bz2`, `.tar.xz`, `.gz`, encrypted archives, and nested archives) with side-file extraction and path/link/free-space safety, and RSA and EC signing key management (PKCS#12, JKS, PEM, and generated local keys).
- `ArchivePaths` adds, replaces, renames and removes entries in one atomic write-back to an unencrypted ZIP, JAR, APK, APK container, 7z, TAR, TAR.GZ or TAR.BZ2. APKs are aligned and signed again.
- `G3MProjectService.ResourceFolders` lists the resource types of a project and the folder of each.

### Changed

- The data cache layout changed (schema 12), so caches written by older versions are rebuilt once. A cache is rebuilt when a texture group file, audio group file or streamed audio file next to its data file changes, appears or goes missing.

### Fixed

- A data file away from its texture group folders or audio group files no longer shows every sprite, background, font and sound on those pages or in those groups as changed. Before, a compare marked them all changed and a patch carried them all.
- A patch made from a data file whose pictures or audio cannot be read carries only the resources with a real change, and says which ones it carries without their pictures or audio. The target keeps its own pictures for them.
- Backgrounds, fonts and tilesets compare by their pictures. A picture redrawn in place shows as changed and is carried by a patch; a picture only moved on its texture page does not show as changed in a compare.
- A streamed sound whose audio file changed shows as changed in a compare, and creating a patch warns that such files have to be shipped with the mod.
- Two copies of the same data file in different folders are still compared when the files next to them differ. Before, the compare said they were identical.
- The sprite frame table of a full compare comes from the same checks as the rest of the report and lists frames that could not be read, instead of decoding every frame again.
- Code compiled before a global script declared a function calls that function once the script is imported. Before, the call ran the script itself and always returned 0.
- A copied script, object, room or timeline whose code has functions inside gets functions of its own, and a copied global script declares them under new names. Before, the game stopped at its start because it could not find the copied functions, and the copy called the functions of the source.
- `ev_cleanup` compiles to the Clean Up event. Before, it compiled to the number of the trigger event.
- A variable named like a function that GameMaker removed before 2.3, such as `room_name` or `object_name`, stays a variable when its code is compiled. Before, reading it gave a function that the game does not have.
- Template strings and the functions new in GameMaker 2026 work inside struct methods and in games that did not use them yet. Before, the game stopped with "Variable not set before reading it".
- `+=`, `++`, `??=` and the other compound assignments compile for `[| ]`, `[? ]`, `[# ]` and `[$ ]`. An index that calls a function or contains `++` is refused, because that would happen twice.
- Numbers such as `0b101` and `1_000` compile, and `globalvar` gives an error that says what to use.
- The room of a new empty data file has the flags and layout of its GameMaker version. Before, the game stopped at it.
- A new data file of `CreateNew2026LTS` has the layout that GameMaker 2026 reads. Before, a game with a font or with something on an asset layer stopped or showed the wrong thing. Such a file from an older version opens correctly and is repaired when it is saved.
- A room whose asset layer lacks one of its lists stays readable after saving.
- Scripts can use `dynamic`. Before, they did not compile.
- A failed or cancelled xdelta run leaves no partial file.
- Saving waits up to two seconds when a virus scan or a sync client holds the old file, instead of failing at once.

## [1.1.10] - 2026-12-11

### Added

- Scripts written for UndertaleModTool also work when they pull in helper files with `#load` or import the `UndertaleModTool` namespace: the loaded files are translated like the script itself. Scripts can use Newtonsoft.Json, as in UndertaleModTool.
- `ScriptGlobals.ExePath` is the folder above the `Scripts` folder that holds the script, directly or in one category folder, as in UndertaleModTool. Such a script may run any other script of that `Scripts` folder. A script outside such a folder gets its own folder.
- A script that builds its own window with the Windows-only UI of UndertaleModTool (Windows Forms, WPF or System.Drawing) fails with a short message that says so, followed by the compiler errors. A compile error list longer than 20 lines says how many more errors there are.

### Changed

- The data cache layout changed (schema 11), so caches written by older versions are rebuilt once.
- Rooms of data files made before GameMaker Studio 2 have an empty layer list instead of none, as in UndertaleModTool, so scripts can go through the layers of any room.

### Fixed

- Opening a file that is not a GameMaker data file says what it is (a zip archive or .g3mpatch, another archive, an xdelta patch, a program, an empty file) and which file to pick instead. A cut-short data file says it is damaged. Before, the message was "Root chunk is "???", not FORM".
- Validating a patch against a data file that is not its original warns in plain words.
- Reading a data file or an audio group no longer writes thousands of lookup lines to the log.
- Patches carry the local variables and argument counts of every code entry, share variable names and keep each entry's own locals. Patches made by older versions, and patches that mix the old and new layout, still apply.
- Code hashes leave out string table positions and include the sprite version and type and the object awake flag, so the same change hashes the same in different files.
- An apply deletes only the code the patch lists as deleted, removes the code of scripts it deletes and code its own import left over, and keeps variables, functions, function scripts of child code entries and events that code still uses. Data without a code locals table is handled too.
- Resources and code a patch's asset order does not name stay where they are. Sprite, background, font and texture owner orders are written together when a patch is made, so an apply reorders only what the patch changed, and resources the patch deletes no longer count as moved.
- A patch whose resources land at other numbers in the target rebuilds its own code from its GML and applies code that occurs twice. Code an earlier patch added stays.
- Texture page items and pages a patch adds get new slots instead of writing over others, ownership follows the target's asset order, and only page folders with a picture count as redrawn pages. A page that a later patch moves to a texture group file stays in the data file when an earlier patch's sprite uses it, and the later patch gets its own page.
- Patches that change scripts, rooms, sounds or objects are created for, applied to and merged on a data file without code, such as a YYC build, and its resources can be exported and imported. A patch that carries code fails there and says that the target has no code. Before, they failed with "Value cannot be null" or "Object reference not set to an instance of an object".
- A patch whose texture page item list is shorter than the target's keeps the items that sprites, backgrounds and fonts of the target still use, such as those of an earlier patch. Before, the apply failed with "references missing TexturePageItem".
- Room instances, tiles and particle systems that two patches add with the same id get a new id when the second patch is applied or the patches are merged, so no two share an id.
- Tags of assets that share a name stay on the right asset after an earlier patch moved them to other numbers.
- A patch that deletes an asset that stays because an earlier patch still uses it rebuilds its own code, so the code points at the right assets.
- A function that a patch moves to another script ends up only under that script, also when the patch carries the code as assembly only or is merged with other patches, including ones that change the same script. When two patches change a script they carry as assembly only, the last patch wins and the merge reports the conflict.
- Resources of one type that share a name are exported to their own folders and read back to the right one. Before, they wrote over each other, and a patch missed a change in the first of them.
- Resources, scripts and code whose names differ only in case (`foo` and `Foo`) stay apart in exports, patches and merges.
- Tileset settings and pictures of every patch are kept when patches merge, including in sequential merges.
- Global init and game end script lists and room orders merge cleanly by name even without `--properties`, including in sequential merges.
- Sprites in GameMaker 2024.6+ data files with zero collision masks and an inverted bounding box load instead of throwing on a negative mask size.. Before, they shared a folder, so one wrote over the other.
- A patch notices a change of any tileset setting, such as transparency, smoothing, tile separation or tile ids. Before, a patch that changed only these left the tileset out.
- A patch carries only the tilesets it changed, and a merge keeps the tilesets that each patch changed. Before, a patch that changed one carried all of them, and the last patch of a merge won over the rest.
- New code whose name ends like a hashed folder name (two underscores and 12 hex digits) is kept by the apply. Before, it was removed as code the patch does not list.
- Asset tags stay on their assets when an apply moves or deletes assets, and tags of new assets resolve after the import.
- Sounds are placed by audio group name, and a failed audio group write makes the apply fail.
- Scripts made from top-level GameMaker Studio 1 script code get the right name.
- Merging keeps the original asset and code order, keeps event actions, gives new sounds from different patches their own audio slots and writes code metadata when no patch has the full list.
- A patch that adds sounds stored in an external audio group keeps them when the patch has no audio for them, which happens when a patch is made from an xdelta next to the original audio group files. The sounds point at their group entry, as in the mod's data file. Before, they were skipped and the game crashed with "invalid reference to (sound)".
- A patch that adds a sound played from a separate audio file keeps it. Before, it was skipped too.
- A sound whose audio group does not exist in the target makes the apply fail and names the sound instead of being skipped.
- Patch create no longer takes audio from an audio group file that is the same as the original's, such as the copies next to an xdelta output. A sound the mod moved to another entry of that group is saved with its settings and entry number only. Before, the clip that sat at the new entry in the original file was saved and written over the mod's clip when the patch was applied.
- Patch create warns once, with the sound names, when the audio group files next to the data file do not have the audio of sounds it saves. Patch apply warns when new sounds point at audio group entries or audio files that are not next to the data file.
- A sound of an external audio group whose clip the mod moved to another entry of the group file is part of the patch and points at the new entry. Before, it counted as unchanged when the clip itself was the same, so it kept the old entry number and played the wrong clip with the mod's group files.
- Rooms keep the effect properties of their layers, the sequences, nine slices, particle systems and text items of their asset layers, and the difference between an empty and a missing effect type when a patch adds or changes them. Before, a new room or layer lost them. A room is compared by everything a patch carries for it.
- A patched room whose asset layer the patch built anew reads back. Before, a list the version writes was left out, and the saved file failed to read with "Reading out of chunk bounds".
- A patch that adds resources without changing code keeps their order. Before, the new resources were added by name, so their numbers differed from the mod's.
- Texture pages stored in a texture group file are carried by a patch as external pages with their size and place in the group. Before, the patch held a 1 by 1 placeholder that failed the apply with "Unable to read beyond the end of the stream". Their hash uses these values instead of the picture, an export still writes the picture when the texture group file loads, and a patch made before this version leaves external pages of the target as they are. An external page whose picture cannot be converted is still saved with its size and place.
- Changes a patch cannot apply because the target has no chunk for them (for example tags or sequences in an older file) are reported as warnings of the apply instead of being dropped silently.
- A data file that fails to read after the object counting pass found damage reports the counting error, which points at the damaged chunk, instead of a later "Object reference not set to an instance of an object".
- The progress of a patch create, apply or merge no longer goes back between phases, and an apply inside a merge reports within the merge's progress.
- A project build or resource import that has a texture page folder with a higher number than a missing one fails and names the missing page. Before, the empty page in between failed the save with "No image assigned to embedded texture".
- A shader blob marked present without data is written as absent instead of failing the save with "Value cannot be null".
- A collision mask entry without data is written as an empty mask, and a Spine sprite without a texture blob is written with an empty one, instead of failing the save.
- The mask size error on save names the sprite and the expected and actual sizes.

## [1.1.9] - 2026-12-04

### Added

- `GameMakerEmbeddedAudio.DataLength` gives the size of the audio without reading it into memory.
- `ReferenceIndex.TryUpdate` works like `Update` and returns false when one of the given objects is not an owner, so the caller knows to build the index again.

### Fixed

- A patch that deletes a sprite, object or other resource that another resource deleted by the same patch still uses now deletes both. Deletions run together after the other resources are imported, so a resource the patch stops using is no longer kept as "still referenced".
- An object whose own collision event or parent points at itself can be deleted by a patch.
- Deleting an object shifts the collision events of later objects, deleting a code entry removes its child entries and locals, and deleting a room removes it from the room order.
- A patch that only changes the order of rooms reorders them when applied. Before, it applied nothing.
- A resource that fails to import makes the patch apply fail and names the resource. Before, a broken room or object file was skipped and the apply reported success.
- A failed asset reorder and a collision event whose object cannot be found are reported as failures instead of only logged.
- A script or object whose name contains `_Collision_` is imported as normal code instead of being dropped. A collision code name is split where its object exists and its target resolves, so object names that contain `_Collision_` work on both sides.
- Events without code, such as an empty collision event that stops built-in motion at a solid, are kept when a patch rebuilds the events of an object. An action whose code no longer exists is dropped.
- `ReferenceIndex.Update` scans resources added to or removed from a list without being told, and an update that was cancelled leaves its work for the next one.
- A new code entry with a long name (stored under a hashed folder name) is kept when a patch is applied or merged.
- When the patched output does not match the expected hash, the xdelta fallback writes to a temporary file first, so a failed fallback keeps the patched output. The fallback runs only when it is allowed.
- Audio groups from a sound import that failed are not written next to the data file.
- Patch apply uses the helper files stored in the patch instead of reading them from the working folder.
- A diff hashes sounds together with their external audio groups, like patch and merge do. The data cache layout changed (schema 6), so caches written by older versions are rebuilt once.
- Project export, import and build: a failed update restores every replaced folder and file, build fails when a resource does not import, unsigned fields are read in full, edited tileset pixels are kept, oversized frames get their own texture page, and audio groups are written only after the data file.

### Changed

- Reading a data file is 15 to 35 percent faster and allocates less: instructions are no longer kept in the reverse object map.
- Hashing all resources decodes each texture page once and is 15 to 40 percent faster, which also speeds up patch create, diff and merge.
- bzip2 and QOI texture pages decode about twice as fast.
- The reference index needs about a third less memory (85 to 54 MiB on DELTARUNE chapter 5) and builds faster.
- MD5 of a file reads ahead while it hashes, about 10 percent faster.
- Disassembling every code entry no longer searches the whole variable list for each local variable.
- Each instruction takes 32 bytes instead of 40. A long or double operand is kept in a small separate object, so DELTARUNE chapter 5 holds about 11 MiB less after a read.
- Embedded audio of 64 KiB or more stays in a temporary file until its bytes are asked for, so an open data file holds much less memory. The data file itself is not kept open. Hashing and exporting read each entry once without keeping it. Writing the model reads those entries back from the temporary file, so a write of a file with much embedded audio takes about 10 percent longer. The temporary file takes space on the drive of the temporary folder while the model is open: a read leaves at least 1 GiB free there and keeps the audio that does not fit in memory, and the file is deleted on dispose (on Windows also when the process ends).

## [1.1.8] - 2026-11-28

### Fixed

- Reading a `.yy` sound whose audio file is larger than 2 GB fails with a message that names the file instead of an out-of-memory error.

### Changed

- The package ships a symbols package with Source Link, so a debugger can step into G3MLib code.

## [1.1.7] - 2026-11-25

### Fixed

- Merging patches no longer loses an edit when another patch deletes an object. An object's content hash included its position in the list, so a patch that deleted one object made every later object look changed and could overwrite another patch's edit to it, in both the fast and the sequential merge. The hash no longer depends on the position.
- A sound in an external audio group keeps the audio number a patch gives it. The slot check added in 1.1.6 now applies only to sounds in the embedded audio group.
- The data cache layout changed again (schema 5), so caches written by older versions are rebuilt once.

## [1.1.6] - 2026-11-25

### Fixed

- A diff, patch or merge no longer reports hundreds of sprites and embedded textures as changed when nothing changed. Reading a second data file blanked the shared 1x1 placeholder texture of every file after the first (disposing one file disposed it for all), so the textures that point at it hashed differently in the second file.
- A sprite frame that only moved to another spot or page of the texture atlas hashes the same while its pixels match, so a repacked atlas no longer marks untouched sprites as changed. A real pixel change still does.
- A sound that only moved to another audio slot hashes the same while its audio matches. The slot only counts when the audio cannot be hashed.
- Merging patches one after another no longer lets two new sounds that name the same audio slot overwrite each other's audio: a new sound whose slot is held by another sound gets a free slot and keeps its own audio.
- The data cache layout changed (schema 4), so caches written by older versions are rebuilt once.

## [1.1.5] - 2026-11-20

### Fixed

- A project export no longer fails with "Access to the path ... is denied" when a virus scanner or sync tool still holds freshly written files: moving the staging folders and deleting the old ones is retried for a short time, a folder that still cannot be renamed is copied, and a leftover staging folder never turns a finished export into a failure.
- Sub-projects inherit `AllowScripts` and the script message and warning handlers of the project that lists them. Before, an untrusted project with scripts turned off still ran the scripts of its sub-projects.
- Export folder names stay distinct: a resource named like the generated folder of another (`a_b__` plus 12 hex digits) now gets its own hash suffix. Other names keep their folders.
- Version detection of the font glyph layout skips fonts without glyphs and uses the first font that has some, so a file whose first font is empty no longer fails with "Reading out of chunk bounds".
- Writing one data object from several threads at once no longer fails with a `NullReferenceException`: the writes take turns.
- A font chunk whose pointer leads outside the chunk fails with a message that names the chunk and the font.
- A 2024.14.1 file whose last background ends inside the chunk end padding is detected, so it no longer drifts into "Invalid boolean value" errors.
- A folder move that must fall back to copying builds the copy beside the target and renames it, never leaves a half copy, and only retries sharing violations, lock violations and access denied.
- A project export moves the old type folders aside before it moves the new ones in, and puts them back if a move fails, so a failed export no longer loses an old folder. A folder copy never follows or copies a link and fails with a clear message instead; on systems other than Windows a permission error is not retried.
- Patch archives and exports made by 1.1.4 keep working for code entries named like a hashed folder (`x__` plus 12 hex digits).
- `ScriptInputDialog`, `SimpleTextInput`, `PromptLoadFile`, `PromptSaveFile` and `PromptChooseDirectory` are annotated as returning `string?`: a cancelled prompt returns null.


## [1.1.4] - 2026-11-19

### Security

- Patch archives extracted for a diff are checked for entry names and total size like the ones loaded for an apply, and unsafe manifest paths are skipped. Extraction can be cancelled between entries and chunks.
- `PatchFileSystem` refuses a corrupt `g3mpatch.json`, a JSON `null` manifest included, with the patch path in the message. Export, import and patch paths stay inside their folder.

### Added

- `ScriptGlobals.ScriptInputDialog(title, label, defaultInput, allowMultiline, showDialog)`, the short form that earlier G3MLib hosts offered to scripts; it maps to the seven-argument form and returns the default without asking when `showDialog` is false.
- Macros declared in other code entries, or given in `CompileGroup.Macros` (also filled by `CompileGroup.AddMacros`), are expanded when an entry is compiled. `CompileContext.ExternalMacros` takes the same table. A macro that names itself or grows without end is reported as an error.
- Data files, patch archives and project files are written to a temporary file and then swapped in (`AtomicFile`), so a failed write keeps the old file. Each write uses its own temp file name, a symlinked target keeps its link, and temp files older than a day left by a crash are removed at the next write of the same target.
- `ScriptRunner.RunAsync` takes a `CancellationToken` and a `timeout` (`Timeout.InfiniteTimeSpan` for no limit). A script run without data holds no gate, and a data object the script creates is not gated. Scripts read the token as `ScriptGlobals.CancellationToken`; `ScriptGlobals` members and the library's bulk operations stop at the next call once it is cancelled. `ScriptRunResult.Cancelled` tells a cancelled run from a failed one.
- `GameMakerData.Gate` (`DataAccessGate`) is a reader/writer gate with `BeginRead` and `BeginWrite` scopes, a timeout and a token. Hosts take it to keep a save from racing with a script or an import. The scope of a running script is bound to the thread that runs it, so a host must not save or import from a callback that runs on that thread while the script waits, such as a click handler during a script dialog. Scripts, resource import, `ResourceImportService.ImportAssetOrder`, `ReferenceIndex.ClearUsages` and `G3MProjectService.Build` take it as a writer; data file writes, `ExportTypes`, `ExportSelectiveExceptCode` and `G3MProjectService.Export` and `Update` take it as a reader.
- `GameMakerGeneralInfo.BranchSource` names the chunk that decided the LTS branch while reading. `SetLTS` takes an optional `source`.
- `ReferenceIndex.ClearUsages(target)` sets every model reference to the target to none and removes it from lists that hold it, so it can be deleted. It returns `ClearedReferences` with `Undo()`; uses in code are listed in `Skipped`.
- `RenameService.IsValidName` and `RenameService.IsNameInUse` expose the name rules that renames already apply.
- `ResourceImportService.Import("CodeEntries", ...)` compiles the `.gml` file of each exported code entry folder, with one result per entry and an optional name filter. Entries with only an `.asm` file are skipped. Project import uses it too.
- `DataIntegrityResult.Issues` lists every error and repair as an `IntegrityIssue` with `Severity`, `Code` (such as `ROOM.MissingSprite`), `Chunk`, `Resource` and `Message`. `Errors` and `Repairs` keep the same text.
- `ExportSounds` and `AudioGroupReader` take a null data file path: the audio held in the data file itself (group 0) is then written into the sound folder, and `ImportSounds` reads it back.
- `ResourceCloneService.Clone(data, source, newName)` copies a resource in memory: objects, scripts, sprites, paths, animation curves, sounds, fonts, shaders, timelines, backgrounds, rooms, sequences, particle systems and extensions. The copy owns its events, layers, frames and tracks, and shares other resources, texture page items, variables and functions. Code entries and locals named after the resource are copied and renamed with the `RenameService` rules, a room gets new instance ids and joins the room order. `ResourceClone.Undo()` removes everything the copy added. Instance ids and strings that later edits depend on are kept. A room copy takes instance ids above every id in the file, even when `GeneralInfo.LastObj` is lower. The function entries of a copied script or object are copied with it, child code entries get unique names, and `ResourceClone.SharedCode` lists the code entries the copy shares with the source. `Clone` runs its checks inside the data gate and takes an optional `timeout` and `cancellationToken` for the wait. Code entries, functions, variables, locals, audio groups, texture groups, filter effects and embedded audio and textures throw `NotSupportedException`.
- `ExportExtensions` takes an optional name filter, like the other resource types, so one extension can be exported. The import already accepted a filter.
- `ClearedReferences.ChangedOwners` lists the owners whose references were cleared, for `ReferenceIndex.Update` after `Undo` and for refreshing a UI.
- `GameMakerTexturePageItem.PrepareReplace` does the image work of `ReplaceTexture` and returns a `PreparedTextureReplace`; its `Commit()` only swaps the page image, so hosts can prepare outside a write lock. `Commit()` throws `InvalidOperationException` when the page image changed or the item was pointed at another page or cleared.
- `G3MLib.Benchmarks` prints comparison rows with `--markdown`, and the README holds new benchmark numbers.

### Fixed

- `AudioGroupFile.Save` over the opened file throws an `IOException` that says the file was saved when reopening it fails; the instance must then be disposed. The path comparison is case sensitive on Linux.
- Font glyph data of 2024.14 and the texture group list of LTS files are read back correctly.
- Nested ternaries and chained `??` compile. An empty `#macro` no longer swallows the next line.
- Saving a YYC file with an empty code chunk works. The last chunk is no longer padded when chunks are written in a different order.
- A BPS patch whose copy starts at or past the write position stops with an error instead of hanging.
- A room with a tile layer that has one empty dimension is refused, and 2024.4 tile padding is detected from the layer data pointer. A sprite with collision masks but no mask bytes no longer reads past the data.
- Importing a project requests the audio group from the JSON group id. Project export keeps the folders of types that failed or were not exported.
- Export folders keep names that differ only in an invalid character apart, and import reads the resource name from the JSON `name`, so a resource named `a:b` imports as `a:b`, not as its folder name. Old exports without a `name` still import by their folder name.
- Merging two patches that make the same edit is a clean merge. Log suppression is reset when a merge fails, so later work keeps logging.
- Diff reports use an LCS with context hunks and a size guard. Event names of keyboard, trigger and gesture events are parsed.
- Merge and import filters find resources in patch archives and exports made before the hash suffix, in both folder name forms. Patched and merged data files, project files and audio group files are written through a temporary file, so a failed write keeps the old file.
- Swallowed exceptions in temp cleanup and JSON fallbacks are logged or narrowed, and debug output goes through `LogService`.

### Changed

- Breaking: an export folder name gets a 12 character hash suffix when a character had to be replaced, such as `a:b` (now `a_b__<hash>`), so two names cannot share a folder. Exports made by 1.1.3 keep their folder names and still import; a new export of such a resource writes a different folder.
- A malformed `g3mpatch.json` makes loading a patch fail with `InvalidDataException`, where 1.1.3 ignored it. Apply, diff and merge return an error result that names the patch path.
- Macro scanning in `CompileGroup` uses the compiler's lexer, so line continuations and CRLF work, and `#macro` inside comments and strings is ignored.

## [1.1.3] - 2026-11-15

### Fixed

- Merging patches that each add entries to the same list no longer loses the entries of all but the last patch. With property merge on, global init scripts, game end scripts, feature flags, tags and the room order are merged by name against the original list: additions and removals from every patch are kept, and the earlier patch's additions come first at a shared spot. A list with repeated names is merged as before.
- A texture page item without a texture page now fails with `InvalidDataException` (`TextureWorker.GetTextureFor` and `ExportAsPNG` name the image, `CutBgra`) or `InvalidOperationException` (`ReplaceTexture`), where a null key escaped from the page cache. `GetEmbeddedTexture(null)` throws `ArgumentNullException`.

### Changed

- Data files are built in memory and copied to a seekable file stream in one write, about four times faster than writing to the file while the writer seeks back for lengths and pointers. A file too large for one buffer is still written directly.
- A data file that was just saved and validated is not parsed again to copy its audio groups, commit it or validate it a second time. Applying a patch to a 12 MB file takes 1.7 s instead of 4.3 s, applying eight merged patches 2.7 s instead of 5.4 s.
- Updated `Microsoft.CodeAnalysis` packages to 5.12.0.

## [1.1.2] - 2026-11-04

### Removed

- `ModConfig` and `ModPatchOperation`, added in 1.1.1. They read the manifest of one mod manager, which does not belong in a general library; an application that needs it reads the manifest itself.

### Security

- Patch archives are refused when an entry name is rooted, holds a drive or stream colon, or has a `..` segment, or when the entries declare more than 4 GiB in total (`PatchFileSystem.MaxTotalPayloadBytes`, settable, `long.MaxValue` removes the limit). Embedded texture paths are joined with a containment check. `g3mpatch.json` larger than 64 MiB is refused.
- Resource names `.`, `..`, trailing dots or spaces and Windows device names are made safe when files are written, with a hash suffix so they cannot collide with another resource. A colon is replaced on every platform.
- Recursion guards in the GML parser (including chained prefix operators), and in the UI node and sequence readers (including their child count pass), so deeply nested input raises an error instead of a stack overflow.
- Allocation caps: image decompression size hint, tile layer size; `MurmurHash` no longer stack-allocates by input length.
- Patch JSON is validated with a streaming reader instead of a DOM. Merge reference scans stop after 2 seconds per pattern and log a warning when one does. `g3mpatch.json` is capped in every load path. Archive entries over 64 MiB are read in chunks. Absolute paths are passed to xdelta.

### Fixed

- `return` is terminated with a semicolon again when `DecompileSettings.UseSemicolon` is off, as the setting documents, so a following statement that starts with `(` or `[` is not read as part of the returned value.

### Changed

- `PatchFileSystem.MaxPayloadBytes` now holds the payload size cap that `ModConfig` carried, lowered from 4 GiB to the 2 GiB an array can hold, so a larger payload is refused with a clear error.
- `ProjectContext.AllowScripts` can be set to false by a host that opens untrusted projects; it stays true by default.
- An in-memory patch apply writes no files: audio groups stored outside the data file are skipped, where 1.1.1 rewrote the group files next to the data file.
- `ResourceImportService.Import` with a dictionary of names checks every type before importing, so an unsupported type no longer leaves a half-applied import.

## [1.1.1] - 2026-11-03

### Added

- `PatchService.ApplyPatchAsync` overloads that patch a `GameMakerData` in memory, from a file or a stream, with an optional validation pass before any change; `ModConfig` reads a mod `mod_config.json` and lists its patch operations.
- `GameMakerData.LoadWarnings` and `MayLoseDataOnSave`: the warnings raised while a data file was read, and whether saving could lose data.
- `ChunkDigests` to hash every chunk of a data file without parsing it and to compare two files; `GameMakerChunk.Offset`.
- `ReferenceIndex.FindTileUses` and `ReferenceIndex.ClassifyString`.
- `RepackPlan.Pages` with the size, fill and item count of every planned page.
- `ResourceImportService.Import` overloads that import only named entries.
- `DebugDataGenerator` builds GameMaker 1.4 debugger data (`.yydebug`) from a data file as decompiled text, assembler text or full assembler text; `GameMakerDebugIO.Write` saves it.

### Fixed

- Texture page repack no longer stops with an out of range error for frames at a page edge, and builds each page in one pass.
- Code compiled from a function script now decompiles: the child code entry is placed after its root entry.
- `DecompileSettings.UseSemicolon` now applies to `return`.

## [1.1.0] - 2026-11-01

### Added

- Project format: export a data file to a GameMaker-style folder with a `.g3mproj` file, full or delta, and rebuild it byte-identical; `OpenAsync` returns a resource index without exporting.
- Project export reports progress per resource and can be cancelled, which leaves the project folder unchanged; `G3MProjectService.Update` writes only the named resources into an existing project folder, so a rename does not need a full export.
- `ReadAsync` and `WriteAsync` with progress and cancellation.
- Cancellation tokens for patch create, validate and apply, merge, diff, and resource export, import and hashing.
- Structured compiler diagnostics with severity, code and span, and a public GML tokenizer.
- Decompiler source map and disassembly line map.
- Reverse reference index with find usages and unreferenced assets, and a rename service for resources, variables and functions.
- `ModelLock` and a documented thread rule for the data model.
- `ScriptGlobals` and `ScriptRunner`, shared by every host.
- `TexturePageRepacker` to add or replace sprite frames and repack texture pages, with `RepackOptions` (page size, border, power of two, maximum item size, keep-alone predicate, group key) and a read-only `Plan` step; `PageEditor` for direct page edits.
- Batch forms of resource export and import with per item results, progress and cancellation; `FrameExporter` for PNG frame export with page eviction.
- `AudioGroupFile` to read, add, replace, remove and compact entries of an audio group file.
- `CodeImportGroup.Import` with dry run and stage modes and a result per operation, including line and column of compiler errors.
- Batch rename plans, lazy `FindUsages`, and `FindUnreferenced` for assets, strings, variables, functions, audio, texture items and empty pages.
- `DataLookup` for name lookups, `DataRepair` for code locals and variable counters, and ordered chunk writing.
- Readers and writers for GameMaker `.yy` sprites, sounds, scripts, objects and rooms.
- Unknown chunks are kept and written back unchanged.

### Fixed

- Format gaps in room, sequence, particle emitter, version detection and GEN8 handling; resource ids outside the table are kept.
- Compile and lint now fail on compiler errors.
- The GML compiler accepts `return` before `}`, indexing a call result such as `f()[i]`, and template strings in LTS data.

### Changed

- Full sprite export of a large game takes about 18 s instead of about 52 s.
- Texture pages decode in parallel and frames that share a rectangle are encoded once.
- Sprite import uses the shared texture group packer: new sprites are created in file name order with a 2 pixel border and generated border pixels, so page layouts differ from 1.0.1. Importing a large sprite set is about 39 percent faster.
- Sound import writes each audio group file once per batch instead of once per sound.
- Merge and patch timings match 1.0.1 within measurement noise.
- Numbers are formatted and strings compared with invariant culture and ordinal rules, so results no longer depend on the machine's language.
- Public methods throw `ArgumentNullException` for a null argument they would otherwise dereference.

## [1.0.1] - 2026-09-12

### Added

- Library name and version in patch manifests, separate from the host application.
- Per-operation logging, progress, and xdelta configuration.
- Benchmarks for data I/O, GML, resources, caches, and patches.

### Fixed

- Data and audio-group output recovery when file replacement fails.
- Patch application, sequential merging, and resource path validation.
- ImageMagick resource disposal during texture hashing.
- Buffered chunk boundaries when reading different-sized chunks.

### Changed

- Reduced texture-hashing allocations.
- Smaller read buffers and indexed function lookup during decompilation.
- Removed unused merge code and game-specific debug output.

## [1.0.0] - 2026-09-06

### Added

- Standalone .NET 10 library for GameMaker data files.
- Data reading and writing, GML compilation and decompilation.
- Patching, merging, resource import/export, and legacy script translation.
