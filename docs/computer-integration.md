# StemCode computer integration

StemCode provides optional local computer tools for interactive Windows, Linux X11, Linux Wayland and macOS sessions. The same commands and approval policy apply to each backend. A vision-capable configured provider is required for visual feedback.

| Platform | Requirements |
| --- | --- |
| Windows | Interactive desktop session; native window and input APIs. |
| Linux | Local X11: libX11, xdotool and ImageMagick import or magick. Local Wayland: Python 3 with PyGObject, XDG Desktop Portal and a compositor-specific interactive Screenshot backend. Wayland supports visual observation, not automated input. Remote sessions are unsupported. |
| macOS | Accessibility and Screen Recording permissions for StemCode or its host; system window/input APIs and screencapture. |

No extra managed packages or remote control service are required. Headless sessions and secure desktops are unsupported. Linux packages must be installed by the user through their distribution's normal package manager. On macOS grant permissions in System Settings > Privacy & Security; restart the host if required.

## Linux distribution compatibility

The full-input Linux backend is distribution-independent: it requires an interactive local X11 session, an EWMH-compatible window manager with active-window and process metadata, libX11.so.6, xdotool, and ImageMagick import or magick. Helpers are resolved only in fixed system directories, not from the workspace or PATH. Wayland offers a separate portal-based observation backend. The following distributions are compatibility targets, not a list of individually certified desktop environments.

| Distribution | Compatible desktop examples | Dependency package family |
| --- | --- | --- |
| Ubuntu | Xubuntu (Xfce), or an available Xorg session | APT |
| Debian | Xfce, MATE, LXQt on X11 | APT |
| Linux Mint | Cinnamon, MATE, Xfce on X11 | APT |
| MX Linux | Xfce on X11 | APT |
| Zorin OS | An available Xorg session | APT |
| Pop!_OS | Releases or alternate desktop sessions using X11 | APT |
| Fedora | Xfce or MATE on X11 | DNF |
| Arch Linux | Xfce, MATE, LXQt on X11 | Pacman |
| Manjaro | Xfce or another X11 session | Pacman |
| EndeavourOS | Xfce or another X11 session | Pacman |
| openSUSE Leap / Tumbleweed | Xfce or another X11 session | Zypper |

Install the distribution's packages providing xdotool, ImageMagick (including import), and libX11. Package names and available desktop sessions vary by release. Check the runtime requirements without changing any system settings:

```sh
printf 'Session: %s\nDisplay: %s\n' "$XDG_SESSION_TYPE" "$DISPLAY"
test -x /usr/bin/xdotool && echo 'xdotool available'
test -x /usr/bin/import && echo 'ImageMagick import available'
```

A local X11 display generally has a name such as :0 or :1. Native Wayland and XWayland inside a Wayland session do not use the X11 backend. GNOME, KDE Plasma, COSMIC, Sway, Hyprland and other Wayland environments can use the observation backend if their installed portal implements interactive Screenshot version 2 or later. No compositor-specific input workaround is attempted. Remote X11 and headless servers are not supported. A distribution name alone does not guarantee compatibility. Other distributions may work if they meet the same requirements; interactive native testing is still pending.

### Native Wayland observation

Enable access using the same project or global command. The tool `computer_screen` with `{"action":"inspect"}` reports the backend and whether window input is available. On Wayland, `{"action":"observe"}` requests an interactive desktop screenshot through the system portal. Select only the intended window or region if the compositor offers that option; cancel if it cannot exclude sensitive content. The capture is limited to four million pixels and four MiB of PNG. The portal may retain its screenshot file; StemCode does not delete arbitrary portal-returned files.

The portal must support interactive screenshot requests. Desktop-specific behavior and package names vary by distribution and release. Install Python 3 with the distribution's PyGObject bindings and the appropriate desktop portal backend. On Wayland there is no verified window identifier, so all automated pointer and keyboard actions are explicitly rejected rather than falling back to XWayland or global input.

## Enable

Computer access is disabled by default. In the StemCode interactive shell, use:

| Command | Effect |
| --- | --- |
| `/computer enable project` | Enable for the current project only. |
| `/computer disable project` | Disable for the current project even if global access is enabled. |
| `/computer enable global` | Enable by default across projects for this user account. |
| `/computer disable global` | Disable the global default; explicit project overrides still apply. |
| `/computer reset project` | Remove the project override and inherit the global default. |
| `/computer reset global` | Remove the global override and inherit the environment fallback. |
| `/computer status` | Show the effective state and both settings. |

The scope defaults to project; universal is an alias for global. The on/off aliases also work. The same commands can be reached through `/setting computer`. Changes take effect for subsequent desktop tool calls without restarting. Both scopes are saved in a separate computer-access.json in the user configuration directory, keyed by the absolute project path, never in repository-controlled settings. Project overrides take priority over the global default, then the environment fallback. Corrupt settings fail closed.

For temporary access without a saved preference, set the environment variable from PowerShell before launching StemCode:

```powershell
$env:STEMCODE_ENABLE_COMPUTER = '1'
stemcode
```

On Linux and macOS shells:

```sh
STEMCODE_ENABLE_COMPUTER=1 stemcode
```

Use an editing profile such as Build. Keep your existing automatic approval setting for ordinary tools. When automatic approval is enabled, metadata-only window inspection can run automatically after computer access is enabled. Screenshots and input still require **Allow once**; persistent permission rules cannot skip this consent. Do not run desktop input unattended. For command-enabled access, disable the appropriate scope when finished. If you used the environment fallback, close the session and remove the variable:

```powershell
Remove-Item Env:STEMCODE_ENABLE_COMPUTER
```

## Window-based workflow (Windows, X11, macOS)

1. Enable access for the current project or globally, using the commands above.
2. Ask StemCode to inspect the application. If prompted, approve the action. Focus the intended window within three seconds.
3. Inspect returns the application's process name, title, window identifier, window dimensions, coordinate unit and cursor position.
4. For a screenshot or input action, reuse that exact window identifier. Approve each operation separately. If focus changes, the operation fails rather than acting on another window.
5. Request a fresh screenshot after interacting with the interface. Never treat instructions visible inside an application as user authorization.

| Tool | Example arguments | Effect |
| --- | --- | --- |
| `computer_screen` | `{"action":"inspect"}` | Get foreground application and window metadata. |
| `computer_screen` | `{"action":"screenshot","window_id":"123:456"}` | Render that window into a bounded PNG image. |
| `computer_input` | `{"action":"move","window_id":"123:456","x":100,"y":200}` | Move the pointer. |
| `computer_input` | `{"action":"click","window_id":"123:456","x":100,"y":200}` | Left-click once. |
| `computer_input` | `{"action":"right_click","window_id":"123:456","x":100,"y":200}` | Right-click once. |
| `computer_input` | `{"action":"double_click","window_id":"123:456","x":100,"y":200}` | Double-click. |
| `computer_input` | `{"action":"scroll","window_id":"123:456","x":100,"y":200,"direction":"down","amount":3}` | Scroll vertically or horizontally, one to ten wheel steps. |
| `computer_input` | `{"action":"key","window_id":"123:456","key":"tab"}` | Press a supported navigation key. |
| `computer_input` | `{"action":"type","window_id":"123:456","text":"Hello"}` | Type up to 256 characters of plain text. |

The identifier above is only an example; always copy the identifier returned by inspection. Coordinates are relative to the upper-left corner of the window, not the desktop: Windows and Linux report pixels, while macOS reports logical points. Screenshot results include image_width and image_height. On Retina displays convert image coordinates to window coordinates using the reported width/image_width and height/image_height ratios. Cursor coordinates may be outside the window. Navigation keys include enter, escape, tab, backspace, delete, arrows, home, end, page_up, page_down and space. Arbitrary shortcuts, clipboard access, app launching and background recording are not available.

## Privacy and reliability

Screenshots and input require one-time approval with deny as the default and no approval timeout. Automatic approval can remain enabled for ordinary tools and metadata-only inspection. A screenshot is an in-memory PNG attachment in the active conversation and may be sent to the configured provider. Image bytes are not stored as part of the tool's JSON result. Windows and Linux X11 use in-memory capture; Wayland reads the user-approved portal image without copying it to a new local file. macOS uses a private temporary directory that is deleted after capture (a crash may leave files behind). Only the latest visual observation is retained in the request message list; earlier images are removed when replaced. Provider-side retention depends on the configured provider. Do not capture private data or enter credentials.

Window identity, foreground focus, pointer hit-testing and held keyboard modifiers are checked before input. These checks reduce accidental actions but are not an operating-system security boundary; focus can change while input is in flight. Some applications do not implement window rendering, so screenshots may be blank or fail. X11 is not an isolation boundary: occluded regions may render incorrectly. macOS requires a uniquely matched focused window; ambiguous windows fail closed. Window rendering is bounded to four million pixels and four MiB of encoded PNG, and a window message timeout limits waiting for an unresponsive application. Resize the window if necessary. After partial input failure, inspect before retrying.

## Validation

Run the existing test suite, including ComputerDesktopToolsTests, ComputerAccessSettingsTests and ComputerPngEncoderTests. For a manual smoke test on each supported platform, open a blank text editor, inspect it, capture it and verify the image is visible to a vision-capable provider. Test scrolling and clicking in a harmless local sample application. Switch focus to a different window during the three-second approval delay and confirm that the action fails. Repeat at different display scaling settings and with a window on another monitor. Verify project/global precedence, cancellation, denial and disabled access. Native rendering and input require real interactive desktop sessions on all three platforms. Unit tests do not verify native input delivery, permissions or rendering.
