# ELB-DockTool v1.2.1

ELB-DockTool is a Windows x64 C# Windows Forms application that organizes receptor preparation, ligand preparation, P2Rank binding-site prediction, AutoDock Vina docking, docking-result interpretation, local phytochemical-data access, and the JARVIS assistant in one graphical workflow.

This repository contains the original application source, application assets, viewer files, JARVIS code and setup scripts, the build script, and the AutoDock Vina executables required by the build. Generated build folders and the IMPPAT-derived data bundle are intentionally excluded.

## Licence

The original ELB-DockTool source code in this repository is released under the **GNU General Public License v3.0 (GPL-3.0-only)**. See [`LICENSE`](LICENSE).

Third-party tools, packages, runtime components, pretrained models, and datasets are not relicensed by the ELB-DockTool licence. They remain subject to their own terms and notices. See [`THIRD-PARTY-NOTICES/`](THIRD-PARTY-NOTICES/DEPENDENCY-LICENSES.md).

**GPL compatibility review required:** this project references Microsoft's `Microsoft.Web.WebView2` SDK. Review the exact Microsoft SDK/runtime terms and their compatibility with GPL-3.0 before distributing compiled binaries. The project licence does not override Microsoft terms or any other third-party licence.

## Main application components

- **Receptor preparation:** PDB receptor inspection, optional PDBFixer/OpenMM repair, cleaning, and Meeko receptor PDBQT preparation.
- **Ligand preparation:** Open Babel-based file conversion, hydrogen handling, 3D generation, and minimization.
- **Binding-site prediction:** P2Rank execution, ranked-pocket display, 3D pocket inspection, and pocket-centre transfer to grid settings.
- **Docking:** AutoDock Vina configuration, execution, and monitoring.
- **Results interpretation:** pose separation, PDB/MOL2 conversion, interactive 3D visualization, and interaction inspection.
- **Redocking validation:** native ligand reference handling, separate preparation workflows, pose reconstruction, graph-based heavy-atom mapping, and symmetry-aware no-fit RMSD.
- **Phytochemical Library:** local lookup using an optional IMPPAT-derived SQLite/SDF data bundle.
- **JARVIS:** application command routing, research-query routes, and local voice processing with optional cloud responses.

ELB-DockTool coordinates established third-party components; it does not claim ownership of their underlying scientific algorithms.

## Build requirements

- Windows 10/11, x64.
- Visual Studio 2022 or .NET 8 SDK.
- Internet access for NuGet package restore and optional dependency setup.
- Microsoft Edge WebView2 Runtime for the embedded viewer.
- A compatible 64-bit Python environment for Meeko, PDBFixer/OpenMM, RDKit, and configured research packages.
- Java 17 or later for P2Rank. Java 8 or later is used by the PaDEL route.

## Build the application

1. Clone or download this repository.
2. Open `src/ELB_DockTool/ELB_DockTool.csproj` in Visual Studio, or open a Windows Command Prompt.
3. Run `src/ELB_DockTool/BUILD_EXE.bat`.
4. The build script restores NuGet dependencies and publishes a self-contained Windows x64 folder in `src/ELB_DockTool/publish/`.
5. Keep the complete `publish` folder together when launching ELB-DockTool.

The build script copies `vina.exe` and `vina_split.exe` from `src/ELB_DockTool/dist/` into the publish folder. Their Apache License 2.0 text and notice are retained in `THIRD-PARTY-NOTICES/AutoDock-Vina/`.

## External dependencies and first-run setup

These components are external dependencies and are not included as source code in this repository:

- **Open Babel:** a separately installed executable. Configure its path in ELB-DockTool.
- **Meeko:** installed in a configured Python environment and invoked through its command-line interface.
- **PDBFixer/OpenMM:** installed/configured through the receptor-preparation environment.
- **P2Rank:** downloaded by Tool Setup and run using Java.
- **JARVIS voice:** whisper.cpp, Silero VAD, and openWakeWord runtime/model files are downloaded through Voice Setup. Speech transcription runs locally after setup.
- **PaDEL:** requires a compatible PaDELPy/Python environment and Java.

See `THIRD-PARTY-NOTICES/DEPENDENCY-LICENSES.md` for the component inventory and upstream links.

## IMPPAT data are not included in this public repository

The ELB-DockTool source supports the local IMPPAT-derived workflow, but this repository does **not** include the SQLite database, source TSV datasets, SDF structure archives, or SwissADME cache files.

The supplied IMPPAT notice identifies the source data under CC BY-NC-ND 4.0. The application’s transformed SQLite index is a separate data artefact; the project’s GPL-3.0 licence does not grant rights to redistribute it. The public repository therefore contains only an empty `src/ELB_DockTool/Data/` placeholder with the required filenames documented.

Without an authorized local data bundle, the offline Phytochemical Library search and local structure-preview functions will be unavailable. Other application modules can still be built and used. Obtain data from the official IMPPAT source and confirm the current terms before copying data into a public release.

Official resource: https://cb.imsc.res.in/imppat/  
Download/licensing information: https://cb.imsc.res.in/imppat/download

## Repository structure

```text
ELB-DockTool/
├── LICENSE
├── README.md
├── .gitignore
├── THIRD-PARTY-NOTICES/
└── src/
    └── ELB_DockTool/
        ├── ELB_DockTool.csproj
        ├── BUILD_EXE.bat
        ├── *.cs
        ├── assets/
        ├── Data/                 # empty placeholder; restricted data not included
        ├── dist/                 # AutoDock Vina executables
        ├── InterpretationViewer/
        ├── JARVIS/
        └── Modules/
```

## Scientific attribution

When using ELB-DockTool in research, cite the software release and the underlying tools and data resources actually used. The ELB-DockTool citation does not replace citations to AutoDock Vina, P2Rank, Meeko, Open Babel, IMPPAT, or other external resources.
