# ATOMIC Slicer

A local desktop slicer for the stock Creality Ender-5 Pro. It opens binary and ASCII STL files, arranges parts on a 3D build plate, and exports Marlin `.gcode` files through CuraEngine.

## Run on Linux

Install Node.js 24, npm, and Cura with its matching CuraEngine. On Fedora the packages are `cura` and `CuraEngine`. The default Cura definitions directory is `/usr/share/cura/resources/definitions`. Set `CURA_DEFINITIONS` if Cura is installed elsewhere and `CURA_ENGINE` if the engine executable is outside your path.

From this directory, run:

```sh
npm ci
npm start
```

If npm skipped Electron's binary download, run `npm run setup:electron`. Once built, `./launch.sh` starts the app directly. To add it to the desktop menu from the standard ATOMIC checkout at `~/Projects/atomic`, run:

```sh
install -Dm644 desktop/atomic-slicer.desktop "${XDG_DATA_HOME:-$HOME/.local/share}/applications/atomic-slicer.desktop"
```

## Slice a plate

1. Choose **Browse**, press **Ctrl+O** (**Cmd+O** on macOS), or drag one or more files onto the window. STL coordinates are interpreted as millimetres. The app preserves a model's original orientation when it already has a flat base and fits the printer.
2. Use **Auto-fit** to arrange the parts. It can turn parts by 90° around Z while keeping the same face down. Select a part to rotate it manually or use **Find flat base** to choose a broad flat face. Auto-fit uses rectangular footprints with 4 mm between parts.
3. Check the perspective 3D view or the orthographic **Top** and **Bottom** views. Drag to orbit below the plate and inspect the parts from underneath. Choose PLA or PETG, then set the layer height and infill. The stock profile uses the 220 × 220 × 300 mm build volume, a 0.4 mm nozzle, and 1.75 mm filament. The engine prints all parts together with supports disabled.
4. Under **Printer**, choose **Export G-code** and save the file. Copy it to the printer's card and start the print from the printer.

The default preset is PLA at 200 °C with a 60 °C bed, 0.20 mm layers, and 20% infill. The stock bed is manually levelled.

The printer primes the nozzle with two strokes along the reserved left edge before printing. At the end it lowers the bed by up to 5 mm and parks the nozzle at X0 Y0. Prints with less than 1 mm of Z travel remaining finish with the nozzle in place.

Run `npm test` for layout and CuraEngine integration checks and `npm run build` for type checking and bundling.

[Creality Ender series specifications](https://store.creality.com/au/blogs/all/ender-series-3d-printers-parameter-comparison) · [UltiMaker Ender-5 Cura definition](https://github.com/Ultimaker/Cura/blob/main/resources/definitions/creality_ender5.def.json)
