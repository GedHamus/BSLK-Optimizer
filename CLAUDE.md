# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

A Unity Editor tool (Unity 2022.3, PC/Standalone, VRChat avatars) that builds a separate "club" copy of an avatar wearing one chosen outfit and fits it under the BELKA&STRELKA club limits: 500K triangles, 50 material slots, 150 MB texture memory, 2000 total maxParticles, 1500 PhysBone collision checks, no SPS/DPS/lights. These are club rules, not VRChat rank thresholds. The limits are constants in `BSLKClubOptimizer`.

There is no build system, `.csproj` or package manifest in the repo. The product is the 7 editor scripts in `Assets/BSLK-Optimizer/Editor/`, which users copy into their avatar project. README.md (in Russian) is the user documentation and describes in detail what each optimization does. Keep it in sync when behaviour changes. UI strings, report text and exception messages are in Russian. Code comments are in English.

## Hard constraints

- **No compile-time dependency on VRChat SDK, VRCFury, Poiyomi/Thry or any other package.** The tool must compile in a plain Unity project. All third-party types are reached through reflection (`AppDomain...GetType("...")`, `SerializedObject` property paths, type-name checks). See `BSLKClubSdk.cs` and `BSLKPoiyomi` in `BSLKOptimizerWindow.cs`. Do not add `using VRC...` or `#if` SDK defines.
- **Never modify the source avatar.** All work happens on an `Object.Instantiate` copy and on asset copies under `Assets/BSLK-Optimizer-Generated/<name>/`. Only delete inside the folder that the current run created (see the `catch` in `BSLKClubOptimizer.Create`).
- Everything lives in namespace `BSLK.Optimizer`. The updater recognises valid downloaded files by that string (`ContentMarker`).
- Target C# for Unity 2022.3's compiler. Editor-only APIs everywhere.

## Architecture

The entry point is the menu **BSLK-Optimizer → BSLK-Optimizer**, which opens `BSLKOptimizerWindow`. The window gathers `BSLKClubOptimizer.Options` and calls `BSLKClubOptimizer.Create(source, options)`, a single transaction:

1. Validate (scene object, not Play/Animation mode, not an already-generated result), create a unique output folder, instantiate the copy (`<name> [BELKA]`) and unpack it from its prefab.
2. `CopyAssetGraph`: walk all serialized object references (live ones too, including unsaved/scene-only meshes, materials and clips) and copy materials, clips, controllers, `.asset` files and textures into the output folder. Then repoint the copy at them. This step runs **before** any modification so the originals are never touched.
3. Single-outfit mode: `CaptureOutfit` → `BSLKClubAnimation.FreezeBuildToggles` (VRCFury toggles) → `RemoveDisabled` (keeping bones/dependencies of active components) → `FreezeClips` (pin Active, Renderer.enabled and material swaps in the copied clips) → `BSLKClubAnimation.PruneEmptyLayersAndMenus`.
4. Cleanup (missing scripts, lights, cameras, probes, empty trailing material slots, PhysBone collider links, particle budget).
5. Merging: duplicate textures → identical materials (`BSLKClubMaterials`). Hidden-body triangle removal by ray occlusion (`BSLKClubOcclusion`) runs only if the triangle total is still above the limit. Then come clothing SkinnedMeshRenderer merges and duplicate-slot merges (`BSLKClubGeometry`), and removal of unused blend shapes/bones and selected PhysBone colliders.
6. `BSLKClubTextures.Optimize`: try PC compression (DXT1 for opaque), then halve the resolution down to the minimum. Every candidate is compared in sRGB against the **original** import, and a failed step is rolled back.
7. Save the copied assets and `Club.prefab`, delete copies the prefab no longer depends on, and write `Report.txt` (before/after `Analyze` plus `BSLKClubInsights`).

`Context` carries the state between steps: the copy map, copied paths, removed/fixed paths and notes. The notes become the report.

Files:
- `BSLKClubOptimizer.cs`: the pipeline above, plus `BSLKClubInsights` ("who uses the limits" and PhysBone collision estimates).
- `BSLKOptimizer.cs`: older low-level operations (removal helpers, reports, `Version`/`Contact`/`Discord` constants). It also holds `BSLKClubGeometry` (mesh merging and the decimation/simplifier) and `BSLKClubOcclusion` (hidden-body removal), so it is large.
- `BSLKClubAnimation.cs`: the known VRCFury action schemas, animator layer pruning and expression-menu pruning. It only removes things it recognises exactly.
- `BSLKClubTextures.cs`: adaptive texture compression, plus `BSLKClubMaterials` (texture/material dedupe).
- `BSLKClubSdk.cs`: optional reflection adapter for VRChat SDK performance stats. It also runs build preprocessors (VRCFury etc.) on a temporary clone for the post-build check. Without the SDK, results are "NOT CHECKED", never zero.
- `BSLKOptimizerWindow.cs`: the UI, source/Club visibility switching, cache cleanup, manual simplification and `BSLKPoiyomi` (Thry shader-optimizer integration via reflection).
- `BSLKUpdater.cs`: self-updater. See below.

## Releases and the updater

- Releases are git tags `vX.Y.Z` on GitHub `GedHamus/BSLK-Optimizer`. Commits are named after the version (e.g. `v2.1.0`).
- `BSLKOptimizer.Version` in source stays `"2.0.0"`. Do not bump it. When the updater installs a release, it downloads every file from raw.githubusercontent at that tag and writes the tag into `Version` (`PatchVersionInContent`).
- The updater reads the file list from the **release's own** `BSLKUpdater.cs`: any `"Assets/BSLK-Optimizer/Editor/*.cs"` string literal in it (in practice `UpdateFiles`). **A new editor file must be added to `UpdateFiles`**, or installs will never download it. Keep those literals in the repo-path form: updaters up to v2.1.0 download the union of their own list and the release's, so a file removed from the repo breaks updates for them (404).
- Files are installed into the folder where `BSLKUpdater.cs` lives in the user's project (`InstallFolder`), not the repo path. Files of the old list missing from the release are deleted. Writes are rolled back on a write error, and on a compile error in the plugin's own files (`RollBackOnErrors`: a failed compilation keeps the old domain loaded, so its handler still runs).
- The updater runs once per editor session and never in batch mode, so regression runs don't rewrite their sources.

## Tests

Tests live in `Tests~/`, which Unity ignores on import. They are plain static `Run()` methods that log `PASS:`/`FAIL:` and call `EditorApplication.Exit(0|1)`. They create fixture folders (`ClubTest_<guid>` etc.) and quit the editor, so **never run them in a user's real project**. To run one, copy the editor sources and the test file into `Assets/Editor` of an isolated Unity 2022.3.22f1 project and run:

```text
Unity -batchmode -projectPath <project> -executeMethod BSLKClubRegression.Run -logFile <log>
```

| Test class | Project needs |
| --- | --- |
| `BSLKClubRegression` | Plain Unity. Needs a graphics device (GPU readback): **do not pass `-nographics`**. |
| `BSLKClubOcclusionRegression` | Plain Unity, with graphics. |
| `BSLKClubSdkRegression` | VRChat Base + Avatars SDK and VRCFury. |
| `BSLKPoiyomiRegression` | Poiyomi Toon (`com.poiyomi.toon`). |

To run a single scenario, temporarily comment out the other calls inside that class's `Run()`. There is no filter mechanism.

Local, gitignored test projects already exist in `.validation/`: `UnityProject`, `OcclusionProject`, `SdkProject` and `PoiProject` (its `csc.rsp` references `System.Drawing`). Their `Assets/Editor` holds **copies** of the sources, so re-copy from `Assets/BSLK-Optimizer/Editor/` and `Tests~/` before running. Earlier run logs (`regression-v*.log`, `sdk-tests-v*.log`, …) are in `.validation/` for comparison. Check a log for the last `PASS:`/`FAIL:` line and for compile errors (`error CS`).
