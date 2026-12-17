# AutoBlock
Recognizes and creates blocks of similar entities in a DWG file



# AutoBlock

Automatically find identical geometry in AutoCAD drawings and convert it into blocks, even when rotated at different angles.

**Example:** Select one valve made of four lines → AutoBlock finds similar valves → Enter a block name → All matching valves become blocks.

## 1. Requirements

| Software | Version | Download |
|---|---|---|
| AutoCAD | 2026 Update 1.2 or later | [Autodesk](https://www.autodesk.com/products/autocad/overview) |
| .NET SDK | 10 (Windows x64) | [Download](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) |
| VS Code | Latest | [Download](https://code.visualstudio.com/) |
| C# Dev Kit | Latest | Install inside VS Code |

**Note:** VS Code and C# Dev Kit are optional if you only want to build using the .NET command line.

## 2. Download AutoBlock

**Option A: No Git required**

1. Click the green **Code** button on this repository.
2. Select **Download ZIP**.
3. Extract the folder.

**Option B: Using Git**

```powershell
git clone https://github.com/aryareddy1274-ship-it/AutoBlock.git
cd AutoBlock
```

## 3. Build AutoBlock

1. Open the downloaded folder in VS Code.
2. Open `AutoBlock.csproj`.
3. Check that the three AutoCAD DLL paths point to your installation:

```text
C:\Program Files\Autodesk\AutoCAD 2026\AcMgd.dll
C:\Program Files\Autodesk\AutoCAD 2026\AcDbMgd.dll
C:\Program Files\Autodesk\AutoCAD 2026\AcCoreMgd.dll
```

4. Open the VS Code terminal and run:

```powershell
dotnet build
```

**Expected:** `Build succeeded.`

Your plugin will be created here:

```text
bin\Debug\net10.0-windows\AutoBlock.dll
```

## 4. Load Into AutoCAD

1. Open **AutoCAD 2026**.
2. Open a test DWG.
3. Type `NETLOAD`.
4. Browse to the `AutoBlock.dll` created in Step 3.
5. Click **Open**.

The plugin is now loaded.

## 5. Run AutoBlock

1. Type `AUTOBLOCK`.
2. Select all the lines forming **one reference symbol**.
3. Press **Enter**.
4. AutoBlock searches for matching geometry at any rotation angle.
5. Check the number of matches.
6. Enter **Yes** to convert.
7. Enter a block name, such as `GATE_VALVE`.

**Done!** All matching symbols become references to the same block, with their original positions and rotations preserved.

### Verify

Select a converted symbol and press `Ctrl + 1`.

Properties should show:

- **Type:** Block Reference
- **Name:** GATE_VALVE
- **Rotation:** The detected angle

## 6. Important Limitations

Currently supports:

- ✅ LINE entities
- ✅ Identical geometry at different positions
- ✅ Any XY-plane rotation angle
- ✅ User-defined block names

Not yet supported:

- ❌ Arcs, circles, or polylines
- ❌ Mirrored or scaled symbols
- ❌ Geometry inside existing blocks
- ❌ Automatic separation of valves from connected pipelines

**Always test on a copy of your drawing.**

## 7. Troubleshooting

| Problem | Solution |
|---|---|
| `dotnet` not recognized | Install .NET 10 SDK and restart the terminal |
| `MSB1003` | Run `dotnet build` from the folder containing `AutoBlock.csproj` |
| `CS1705` | Check that the project targets `net10.0-windows` |
| DLL locked by AutoCAD | Close AutoCAD completely, then rebuild |
| `AUTOBLOCK` unknown command | Run `NETLOAD` and load the compiled DLL |
| No matching geometry | Check that the symbols contain identical LINE geometry |

## 8. Updating the Plugin

After changing the source code:

1. Close AutoCAD.
2. Run `dotnet build`.
3. Reopen AutoCAD.
4. Run `NETLOAD` with the updated DLL.

---

**Project status:** Working prototype for AutoCAD 2026 Update 1.2.

**Repository:** https://github.com/aryareddy1274-ship-it/AutoBlock
