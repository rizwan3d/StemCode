# StemCode computer integration

StemCode provides optional local computer tools for interactive Windows, Linux X11, Linux Wayland and macOS sessions. The same commands and approval policy apply to each backend. A vision-capable configured provider is required for visual feedback.

| Platform | Requirements |
| --- | --- |
| Windows | Interactive desktop session; native window and input APIs. |
| Linux | Local X11: libX11, libXtst (for dragging), xdotool and ImageMagick import or magick. Local Wayland: Python 3 with PyGObject, XDG Desktop Portal and a compositor-specific interactive Screenshot backend. Wayland supports visual observation, not automated input. Remote sessions are unsupported. |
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

Enable access using the same project or global command. The tool `computer_screen` with `{"action":"inspect"}` reports the backend and whether window input is available. On Wayland, `{"action":"observe"}` requests an interactive desktop screenshot through the system portal. Select only the intended window or region if the compositor offers that option; cancel if it cannot exclude sensitive content. The source capture is limited to 24 million pixels and 32 MiB; the returned image is automatically resized to at most four MiB of PNG. The portal may retain its screenshot file; StemCode does not delete arbitrary portal-returned files.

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
| `computer_input` | `{"action":"middle_click","window_id":"123:456","x":100,"y":200}` | Middle-click once. |
| `computer_input` | `{"action":"double_click","window_id":"123:456","x":100,"y":200}` | Double-click. |
| `computer_input` | `{"action":"triple_click","window_id":"123:456","x":100,"y":200}` | Triple-click. |
| `computer_input` | `{"action":"drag","window_id":"123:456","start_x":10,"start_y":20,"x":100,"y":200}` | Drag inside the same verified window. |
| `computer_input` | `{"action":"wait","window_id":"123:456","duration_ms":500}` | Wait 100–5000 milliseconds and recheck the window. |
| `computer_input` | `{"action":"scroll","window_id":"123:456","x":100,"y":200,"direction":"down","amount":3}` | Scroll vertically or horizontally, one to ten wheel steps. |
| `computer_input` | `{"action":"key","window_id":"123:456","key":"tab"}` | Press a supported navigation key. |
| `computer_input` | `{"action":"type","window_id":"123:456","text":"Hello"}` | Type up to 256 characters of plain text. |

The identifier above is only an example; always copy the identifier returned by inspection. Coordinates are relative to the upper-left corner of the window, not the desktop: Windows and Linux report pixels, while macOS reports logical points. Screenshot results include image_width and image_height. On Retina displays convert image coordinates to window coordinates using the reported width/image_width and height/image_height ratios. Cursor coordinates may be outside the window. Navigation keys include enter, escape, tab, backspace, delete, arrows, home, end, page_up, page_down and space. Arbitrary shortcuts, app launching and background recording are not available. Approved plain-text clipboard operations and a narrow native background button action are described below.

## Advanced observation and semantic input

Screenshots are resized automatically to a maximum edge of 1600 pixels by default, without enlargement. An optional max_edge of 256–1920 pixels changes that ceiling. Very detailed images are further reduced to fit the four MiB result limit. Native captures use a bounded non-interlaced 8-bit PNG decoder or raw window pixels. Unsupported image formats fail safely.

| Tool action | Arguments | Behavior |
| --- | --- | --- |
| screenshot | window_id, optional max_edge | Automatically resize the approved window image |
| zoom | window_id, x, y, width, height, optional max_edge | Crop a region from a fresh native-resolution capture before resizing |
| tree | window_id | Read a bounded accessibility hierarchy from the verified window |
| element_click | window_id, element_id, element_name, element_role | Resolve a fresh clickable element and click its verified center |

Region coordinates use the reported window units. Image results include image_origin_x, image_origin_y, image_region_width, image_region_height, image_width and image_height. Convert image pixels to window coordinates using the region origin and region-to-image size ratios. The zoom action does not invent extra image detail.

Accessibility inspection uses Windows UI Automation through system Windows PowerShell, macOS AX accessibility APIs, or Linux X11 AT-SPI through Python 3/PyGObject and the Atspi 2.0 bindings. It returns up to 60 nodes, six levels deep, with roles, labels, bounds, depth and clickable flags. It deliberately excludes editable values and secure/password nodes; labels themselves may still contain private information. Applications that do not expose accessibility metadata may return an incomplete tree or fail. Each inspection requires explicit approval. Element identifiers include the path, label, role and bounds; stale or ambiguous identifiers fail, and only a limited set of enabled, visible control roles can be clicked. Focus and hit-testing are rechecked by the native backend. Wayland supports user-selected screenshot observation and resizing only; no window-specific zoom, accessibility targeting or input is claimed.

## Application policy

Application rules are local user preferences, stored outside the repository. Use the exact application name returned by an approved inspection. Rules apply across projects and are case-insensitive.

| Command | Effect |
| --- | --- |
| `/computer app list` | List current rules and allowlist mode |
| `/computer app allow TextEdit` | Permit the named application under the allowlist |
| `/computer app deny TextEdit` | Block the named application |
| `/computer app reset TextEdit` | Remove its rule |
| `/computer app restrict on` | Deny applications without an explicit allow rule |
| `/computer app restrict off` | Restore the default of permitting unlisted applications |

An application allow never grants screenshot or input approval; project/global enablement and the existing consent prompts still apply. Application names are not cryptographically verified identities or OS sandbox rules. When any application is denied or allowlist mode is active, Wayland portal observation is blocked because the portal does not identify a verified application.

## Background application actions

For Windows, macOS and Linux X11, a native button can be invoked without moving the global pointer or sending keyboard events. The application must be explicitly permitted with `/computer app allow NAME`. Start with a foreground inspection and approve a `computer_screen` tree for that exact window. The next desktop action may be `computer_input` with action `background_press`, window_id, element_id, element_name and element_role from that tree. The user may change focus before approving the press. Each press needs its own approval.

The tree is valid for at most two minutes, belongs to the current session and is consumed by a press or invalidated by another desktop operation. Process start time, window identity, application, title, dimensions, element path, name, role, bounds and enabled state are rechecked. The backend uses UI Automation InvokePattern, macOS AXPress, or the AT-SPI native action interface. Only supported button roles are accepted. Some apps activate themselves or change focus when invoked; minimized windows, unsupported elements, arbitrary background typing and mouse input are not supported. Native Wayland background invocation is unavailable.

## Clipboard integration

| Action | Arguments | Effect |
| --- | --- | --- |
| clipboard_read | action only | Read the current plain-text clipboard once |
| clipboard_write | action, text | Replace the clipboard with up to 4096 plain-text characters |

Use these actions with `computer_input`. Both require individual approval, and the clipboard is never monitored automatically. Only plain text is accepted; file lists, rich text, images and binary contents are unsupported. Approved clipboard reads enter the tool result, may be sent to the configured provider and may be stored in conversation or audit history. Do not approve reads when the clipboard contains credentials, personal data or confidential material. Clipboard writes replace existing contents and do not automatically paste into any application.

Clipboard access is global rather than app-scoped. It is blocked whenever an app deny rule or restrictive allowlist is active, because the clipboard source cannot be reliably attributed to an allowed app.

Windows uses the system clipboard through Windows Forms and system PowerShell; macOS uses pbcopy/pbpaste; Linux X11 requires xclip, and Wayland requires wl-clipboard (wl-copy/wl-paste) and compositor support. Clipboard ownership may depend on the display server or clipboard manager. Helpers are resolved only from fixed system locations; no shell is invoked. Native behavior must be verified on actual desktops.

## Session reservation

Use `/computer reserve` to hold the per-user desktop action lock for the current session, after enabling computer integration. Other sessions and independent StemCode processes cannot acquire the lock while it is held. Use `/computer release` to release a reservation from the owning process, including after switching sessions. `/computer status` displays local reservation ownership. Closing the process releases its file handle. Reservations do not persist across restarts, prevent other desktop programs from using the computer, or authorize any action automatically.

## Privacy and reliability

Screenshots and input require one-time approval with deny as the default and no approval timeout. Automatic approval can remain enabled for ordinary tools and metadata-only inspection. A screenshot is an in-memory PNG attachment in the active conversation and may be sent to the configured provider. Image bytes are not stored as part of the tool's JSON result. Windows and Linux X11 use in-memory capture; Wayland reads the user-approved portal image without copying it to a new local file. macOS uses a private temporary directory that is deleted after capture (a crash may leave files behind). Only the latest visual observation is retained in the request message list; earlier images are removed when replaced. Provider-side retention depends on the configured provider. Do not capture private data or enter credentials.

Window identity, foreground focus, pointer hit-testing and held keyboard modifiers are checked before input. These checks reduce accidental actions but are not an operating-system security boundary; focus can change while input is in flight. Some applications do not implement window rendering, so screenshots may be blank or fail. X11 is not an isolation boundary: occluded regions may render incorrectly. macOS requires a uniquely matched focused window; ambiguous windows fail closed. Window capture is bounded to 24 million source pixels and 32 MiB of encoded source PNG. Returned images are limited to four MiB of encoded PNG, and a window message timeout limits waiting for an unresponsive application. Resize the window if necessary. After partial input failure, inspect before retrying.

### Action sequencing and concurrency

Computer actions run sequentially. If an action fails or is denied, later computer calls in the same batch are marked not executed. Independent non-computer tools retain their normal execution policy. Each desktop action holds a per-user local file lease to prevent simultaneous calls by separate StemCode processes. A session can hold the same lock between actions using the reserve command. Dragging is restricted to a single verified window; intermediate points are checked and a button release is attempted in a finally block, even after cancellation. On X11, dragging requires libXtst.so.6 and the XTest extension. A failed drag may have partially changed the application; do not retry without observing it.

## Competitive capability review

The implementation was compared against the public [Claude computer-use tool](https://platform.claude.com/docs/en/agents-and-tools/tool-use/computer-use-tool), [Claude Code desktop integration](https://code.claude.com/docs/en/computer-use), and [Gemini computer-use documentation](https://docs.cloud.google.com/gemini-enterprise-agent-platform/models/computer-use).

| Capability | StemCode status |
| --- | --- |
| Screenshot feedback, pointer, scrolling, typing | Implemented on Windows, X11 and macOS |
| Middle and triple click, bounded waits, same-window drag | Implemented; interactive validation pending |
| Sequential computer calls and stopping after failure | Implemented |
| Cross-process exclusion | Action-level per-user lock |
| Project and global consent | Implemented |
| Application-specific policy and optional allowlist | Implemented; local name-based rules |
| Screenshot resizing and region zoom | Implemented; portal observation resizing only on Wayland |
| Accessibility-tree element targeting | Implemented on Windows, macOS and X11; native validation pending |
| Background native button invocation | Implemented on Windows, macOS and X11; native validation pending |
| Plain-text clipboard | Implemented on Windows, macOS, X11 and compatible Wayland sessions |
| Native Wayland pointer and keyboard control | Not implemented; interactive portal observation only |
| Arbitrary held keys and modifier combinations | Deliberately excluded from this window-scoped input model |

These are implementation statuses, not claims of equivalent native reliability or complete feature parity.

## Validation

Run the existing test suite, including ComputerDesktopToolsTests, ComputerAccessSettingsTests and ComputerPngEncoderTests. For a manual smoke test on each supported platform, open a blank text editor, inspect it, capture it and verify the image is visible to a vision-capable provider. Test scrolling, clicking, dragging and waiting in a harmless local sample application. Test a background button in that sample after changing focus and verify stale, unallowed and disabled targets fail. Verify clipboard read/write with non-sensitive Unicode text, line breaks, limits and denial. Check failure-stop behavior and concurrent process exclusion. Switch focus to a different window during the three-second approval delay and confirm that the action fails. Repeat at different display scaling settings and with a window on another monitor. Verify project/global precedence, cancellation, denial and disabled access. Native rendering and input require real interactive desktop sessions on all three platforms. Unit tests do not verify native input delivery, permissions or rendering.
