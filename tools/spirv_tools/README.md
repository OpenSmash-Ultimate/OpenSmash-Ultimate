# Our SPIRV-Tools changes (the Vulkan shaders' legalization)

`ssbu_glslang.dll` turns gpu_shader.c's HLSL into SPIR-V with glslang 16.6.0, whose HLSL path runs SPIRV-Tools'
legalization passes (`Optimizer::RegisterLegalizationPasses`). Those passes were ~85 % of the SPIR-V stage of
Prepare Shaders. The patch here is against SPIRV-Tools **ef96ed763b43b59b33b31b362f09a02b729fa1c9** (the commit
glslang 16.6.0's `known_good.json` pins) and changes only how fast it runs, never what it writes:

- `def_use_manager.{h,cpp}`: the def-use index without `std::set` / `std::unordered_map` nodes. Users of each
  definition in a flat open-addressing map by the definition's unique id, each list sorted by the user's unique id
  (the order `std::set<UserEntry, UserEntryLess>` iterated in, and its "next after this one" rule when a callback
  changes the users); ids' definitions in a vector by id; small lists inline.
- `eliminate_dead_functions_util.cpp`: no non-semantic search (which built the whole module's def-use index)
  when the module has no `NonSemantic.*` import.

Measured (OTTIMIZZAZIONE_OS_2012.md, "Build time round 3"): fixed sample of 1,304 keys, SPIR-V byte-identical
1,304 / 1,304; glslang + passes 94.3 s -> 67.6 s single process. Not yet wired into the build: the DLL is
Khronos' release libraries + tools/glslang_shim.c (prebuilt by the glslang-release workflow); using this needs
SPIRV-Tools built from source at that commit with the patch (cmake + ninja, ~1 min on 12 threads).
