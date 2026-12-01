# StemCode computer integration

StemCode provides optional local desktop tools for interactive Windows sessions. No new packages or remote services are required. The primary display is supported; Linux, macOS, secondary monitors and secure desktops are not supported by this initial implementation.

## Enable

Computer access is disabled by default. From PowerShell, set the environment variable before launching StemCode:

```powershell
$env:STEMCODE_ENABLE_COMPUTER = '1'
stemcode
```

Use an editing profile such as Build. Approve each action using **Allow once** when prompted; persistent permission rules do not skip the per-action approval. Do not enable automatic approval or unattended operation for a session with desktop access. Close the session and remove the environment variable when finished:

```powershell
Remove-Item Env:STEMCODE_ENABLE_COMPUTER
```

## Tools

| Tool | Example arguments | Effect |
| --- | --- | --- |
| `computer_screen` | `{"action":"inspect"}` | Get primary screen dimensions and cursor position. |
| `computer_screen` | `{"action":"screenshot"}` | Capture the primary desktop to a local temporary BMP file. |
| `computer_input` | `{"action":"move","x":100,"y":200}` | Move the pointer to primary-display coordinates. |
| `computer_input` | `{"action":"click","x":100,"y":200}` | Move and left-click once. |
| `computer_input` | `{"action":"key","key":"tab"}` | Press a supported navigation key. |
| `computer_input` | `{"action":"type","text":"Hello"}` | Type up to 256 characters of plain text into the focused application. |

Coordinates are physical pixels relative to the upper-left corner of the primary screen. Key input accepts enter, escape, tab, backspace, delete, left, right, up, down, home, end, page_up, page_down and space. Arbitrary shortcuts, shell execution, clipboard access and background recording are not part of these tools.

Screenshots return a local file path, not an image attachment. StemCode registers the file for deletion at the end of the turn. A crash can leave temporary files behind. Do not capture sensitive screens; do not type passwords, private keys, or other secrets. Input acts on the live desktop. After approval there is a three-second delay to return focus to the intended application; verify the application and focus before approving. There is no automatic target-window binding. An input failure can mean some input already occurred; inspect before retrying.

## Validation

Run the existing test suite, including ComputerDesktopToolsTests. For a manual Windows smoke test, open a blank text editor, enable desktop access, inspect screen size, approve a screenshot, then verify movement and typing in that editor only. Check that denying an action leaves the desktop unchanged and that disabling the environment variable prevents desktop access. Test at a non-default display scaling setting as well.
