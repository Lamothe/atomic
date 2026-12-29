# ATOMIC Images

A native GTK image viewer and screenshot tool for ATOMIC Desktop.

- **Open** a local image, or choose **Images** from the file manager's **Open With** menu. Scroll up over the image to zoom in around the pointer, or down to zoom out. **Fit** restores the default window-fitted view; **100%** shows the image at original size. To pan a zoomed image, drag it in **View** mode, middle-drag while using an annotation tool, or use the scrollbars.
- **Capture → Capture Region** hides the viewer while you drag an area of the desktop. Press **Esc** or right-click to cancel. **Capture Screen** grabs the entire active ATOMIC display. App captures are opened in memory, not written to the Screenshots folder or copied to the clipboard.
- **Highlight** draws translucent yellow marks. **Redact** draws opaque black marks. **Undo** removes the last mark. For sensitive details, zoom in and check the entire area is covered before sharing.
- **Copy** (or **Ctrl+C**) puts the edited image on the clipboard as a flattened PNG, ready to paste. It does not save your edits to disk.
- **Save PNG** exports a flattened copy to a file. Both Copy and Save PNG preserve the original image dimensions and include only the rendered pixels, not the source metadata or an editable annotation layer.

The desktop's **Print Screen** and **Shift+Print Screen** shortcuts still save and copy screenshots as before. In-app capture needs an ATOMIC Desktop release that supports the viewer's screenshot command. If you've just updated, sign out and back in to start the new compositor.

Build or run the viewer from the repository root:

```sh
dotnet run --project Applications/Images/src/Atomic.Images -- /path/to/image.png
scripts/build-suite.sh /tmp/atomic-images-stage images
```
