# Browser and computer integration

StemCode already includes a headless browser for rendered page inspection. These optional custom tools add interactive browser workflows and locally confirmed desktop actions without changing the core runtime or its sandbox settings.

## Installation and activation

From the repository root, use Python 3.10 or newer in a virtual environment. Install the optional packages:

```sh
python -m pip install -r scripts/automation/requirements.txt
python -m playwright install chromium
```

For browser-only use, install just Playwright and its Chromium runtime. Desktop interaction additionally needs PyAutoGUI, Pillow, a working graphical session and Tkinter. On Linux it targets an X11 session; Wayland and remote/headless desktops are not supported by this adapter. Operating system accessibility or screen-recording permissions may be required.

Review `scripts/automation/agent-profile.example.json`. Merge its top-level `CustomTools` entries into the workspace's existing `.stemcode/agent-profile.json` without replacing unrelated settings. Keep only the tools you intend to enable. The sample uses `python` on PATH; change it to the virtual environment interpreter if necessary. Restart StemCode to discover the tools. They are not enabled in the repository's default profile.

The existing custom-tool executor applies the configured sandbox and permission policies. If the current sandbox cannot access a browser runtime or a graphical session, the integration may fail; do not weaken workspace protections just to make it work.

## Browser interaction

Example arguments for the browser interaction tool:

```json
{
  "url": "https://example.org",
  "actions": [],
  "screenshot": true
}
```

For interactive workflows, provide up to six actions such as `{"action":"click","selector":"button#next"}` or `{"action":"fill","selector":"#search","text":"documentation"}`. The target must match one element. A limited set of keys is also supported through the press action.

Every call launches a fresh headless Chromium context, returns bounded rendered text and title, and closes the context. The request handler blocks observed cross-origin navigation requests and checks the final page origin after loading and each action. Browser redirects and third-party subresources can still make network requests; this is not an origin-isolation or network-security guarantee. Do not submit passwords, payment details or other secrets. This is a local automation adapter. It does not attach to your personal browser, reuse login sessions, execute arbitrary supplied scripts, or preserve browser state across calls.

## Computer interaction

Example arguments:

```json
{"action":"screenshot"}
```

Other actions include `{"action":"click","x":100,"y":200}`, `{"action":"type","text":"Hello"}`, `{"action":"scroll","amount":-2}`, and `{"action":"press","key":"tab"}`. Each action requires a local confirmation dialog, then waits three seconds to let the user focus the intended window. Declining or closing the dialog cancels the action. Move the pointer to a screen corner to activate the PyAutoGUI fail-safe. Coordinate handling is limited to the primary screen.

Review the visible desktop and close sensitive windows before requesting a screenshot. No background monitoring or automatic screenshot capture is included. Only use these tools for tasks you have permission to perform.

Screenshot output is a local PNG path in a newly created temporary directory. Screenshots are not automatically attached to a model or cleaned up by this adapter; delete the temporary directory after reviewing the image. Do not commit screenshots or share them unintentionally.

## Tests

```sh
python -m unittest discover -s scripts/automation -p "test_*.py"
```

These tests cover argument validation, URL origin normalization, and the desktop decline path without requiring graphical access. To exercise the actual integrations, use a non-sensitive test page and a disposable desktop window with local approval.
