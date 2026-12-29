# Window frames in ATOMIC apps

Use a standard Electron `BrowserWindow` for a regular app window. On ATOMIC’s
Wayland session, the compositor draws its title, hover states and Minimise
and Close buttons. Right-click the title bar for tiling and fullscreen. Put app actions such as refreshing a library in the app UI,
not in a second title bar.

Use `createInlineControlsWindow` only when content needs the title-bar row, as
with ATOMIC Browser’s tabs. Pass the app origin and a selector for the controls’
mount point. This helper supplies inline Minimise and Close buttons on ATOMIC;
it does not lay out or draw a title bar. The platform window menu is available
from the draggable title-bar area on ATOMIC. Tiling is also available from the
dock menu and Super+Left/Right.

On other Linux desktops, the Electron title-bar overlay defaults to Browser’s
dark palette (`#121212` background, `#ededed` symbols).

## GTK apps

`GtkWindowChrome.DecorationLayout` selects the window buttons on ATOMIC; it
leaves styling to the app. When setting a custom background for a libadwaita
`Adw.ToolbarView`, style its `toolbarview > .top-bar` node rather than just the
`headerbar`. The top-bar container also paints the spacing around the header
and any tabs or search controls.
