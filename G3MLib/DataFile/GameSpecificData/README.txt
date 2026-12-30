GameSpecificData supplies game-specific settings for GML decompilation.

Definitions contains JSON files with conditions that match a GameMaker data file. The resolver loads the top-level JSON files from the installed Definitions folder when it exists. Otherwise, it reads definitions embedded in the library.

Analyzer contains the decompiler configuration files referenced by the definitions. The resolver loads each configuration when a matching definition needs it. A host can set GameSpecificResolver.EmbeddedDataAssembly to use the resources in that assembly.
