"""Optional browser and desktop tools for StemCode's JSON stdin protocol."""
import json
import sys
import tempfile
import time
from pathlib import Path
from urllib.parse import urlsplit


class InvalidArguments(ValueError):
    pass


def require(condition, message):
    if not condition:
        raise InvalidArguments(message)


def string(value, name, limit=2000):
    require(isinstance(value, str) and 0 < len(value) <= limit,
            f"{name} must be a nonempty string of at most {limit} characters")
    return value


def integer(value, name, low, high):
    require(type(value) is int and low <= value <= high,
            f"{name} must be an integer between {low} and {high}")
    return value


def only_keys(value, keys):
    require(isinstance(value, dict), "Expected an object")
    require(set(value) <= set(keys), "Unexpected argument")


def web_url(value):
    value = string(value, "url")
    try:
        parts = urlsplit(value)
        port = parts.port
    except ValueError as exc:
        raise InvalidArguments("Invalid URL") from exc
    require(parts.scheme in ("http", "https") and parts.hostname
            and parts.username is None and parts.password is None
            and not any(c.isspace() or ord(c) < 32 for c in value)
            and "\\" not in value,
            "Use an absolute HTTP(S) URL without embedded credentials")
    return value


def origin(value):
    parts = urlsplit(value)
    return (parts.scheme, parts.hostname,
            parts.port or (443 if parts.scheme == "https" else 80))


def browser_args(args):
    only_keys(args, ("url", "actions", "screenshot"))
    url = web_url(args.get("url"))
    screenshot = args.get("screenshot", False)
    require(type(screenshot) is bool, "screenshot must be a boolean")
    actions = args.get("actions", [])
    require(isinstance(actions, list) and len(actions) <= 6,
            "actions must be a list of at most six steps")
    for step in actions:
        require(isinstance(step, dict), "Each action must be an object")
        action = step.get("action")
        require(action in ("click", "fill", "press"), "Unsupported browser action")
        only_keys(step, ("action", "selector", "text") if action == "fill"
                  else ("action", "selector", "key") if action == "press"
                  else ("action", "selector"))
        string(step.get("selector"), "selector", 500)
        if action == "fill":
            string(step.get("text"), "text", 1000)
        if action == "press":
            require(step.get("key") in ("Enter", "Tab", "Escape", "ArrowDown",
                                         "ArrowUp"), "Unsupported browser key")
    return url, actions, screenshot


def artifact():
    return Path(tempfile.mkdtemp(prefix="stemcode-automation-")) / "screenshot.png"


def browser(args):
    url, actions, screenshot = browser_args(args)
    from playwright.sync_api import sync_playwright

    with sync_playwright() as playwright:
        engine = playwright.chromium.launch(headless=True)
        try:
            context = engine.new_context(accept_downloads=False,
                                         service_workers="block",
                                         viewport={"width": 1280, "height": 720})
            try:
                # Keep navigation within the explicitly requested origin.
                # External subresources may still be needed to render a page.
                def route_request(route):
                    request = route.request
                    try:
                        allowed = (urlsplit(request.url).scheme in ("http", "https")
                                   and (not request.is_navigation_request()
                                        or origin(request.url) == origin(url)))
                    except ValueError:
                        allowed = False
                    if allowed:
                        route.continue_()
                    else:
                        route.abort()
                context.route("**/*", route_request)
                page = context.new_page()
                page.set_default_timeout(4000)
                page.goto(url, wait_until="domcontentloaded", timeout=15000)
                if origin(page.url) != origin(url):
                    raise RuntimeError("Navigation left the requested origin")
                for step in actions:
                    target = page.locator(step["selector"])
                    if step["action"] == "click":
                        target.click()
                    elif step["action"] == "fill":
                        target.fill(step["text"])
                    else:
                        target.press(step["key"])
                    if origin(page.url) != origin(url):
                        raise RuntimeError("Navigation left the requested origin")
                if origin(page.url) != origin(url):
                    raise RuntimeError("Navigation left the requested origin")
                result = {"url": page.url, "title": page.title(),
                          "text": page.locator("body").inner_text()[:6000],
                          "actions_completed": len(actions)}
                if screenshot:
                    path = artifact()
                    page.screenshot(path=str(path), timeout=4000)
                    result["screenshot_path"] = str(path)
                return result
            finally:
                context.close()
        finally:
            engine.close()


def desktop_args(args):
    require(isinstance(args, dict), "Expected an object")
    action = args.get("action")
    require(action in ("screenshot", "click", "type", "scroll", "press"),
            "Unsupported desktop action")
    fields = {"screenshot": (), "click": ("x", "y"), "type": ("text",),
              "scroll": ("amount",), "press": ("key",)}
    only_keys(args, ("action", *fields[action]))
    if action == "click":
        integer(args.get("x"), "x", 0, 32767)
        integer(args.get("y"), "y", 0, 32767)
    elif action == "type":
        value = string(args.get("text"), "text", 500)
        require(all(32 <= ord(c) <= 126 for c in value),
                "Desktop typing supports printable ASCII only")
    elif action == "scroll":
        integer(args.get("amount"), "amount", -10, 10)
    elif action == "press":
        require(args.get("key") in ("enter", "tab", "esc", "up", "down",
                                   "left", "right", "backspace"),
                "Unsupported desktop key")
    return action


def confirm_desktop(args):
    # A separate local confirmation remains required even if the agent's
    # general permission settings have been configured to approve tools.
    import tkinter as tk
    from tkinter import messagebox

    root = tk.Tk()
    try:
        root.withdraw()
        root.attributes("-topmost", True)
        details = json.dumps(args, ensure_ascii=True)
        return messagebox.askyesno(
            "StemCode desktop permission",
            "Allow this one desktop action?\n\n" + details +
            "\n\nAfter approval, you have three seconds to focus the intended window."
            "\nMove the pointer to a screen corner to activate the emergency stop.",
            parent=root, default=messagebox.NO)
    finally:
        root.destroy()


def desktop(args):
    action = desktop_args(args)
    import pyautogui as gui

    gui.FAILSAFE = True
    gui.PAUSE = 0.2
    if action == "click":
        require(gui.onScreen(args["x"], args["y"]), "Click is outside the primary screen")
    if not confirm_desktop(args):
        raise RuntimeError("Desktop action declined")
    time.sleep(3)
    gui.failSafeCheck()
    if action == "screenshot":
        path = artifact()
        gui.screenshot().save(path)
        return {"screenshot_path": str(path), "screen_size": list(gui.size())}
    if action == "click":
        gui.click(args["x"], args["y"])
    elif action == "type":
        gui.write(args["text"], interval=0.02)
    elif action == "scroll":
        gui.scroll(args["amount"])
    elif action == "press":
        gui.press(args["key"])
    return {"action": action, "completed": True}


def dispatch(mode, request):
    require(isinstance(request, dict), "Expected a JSON request object")
    args = request.get("arguments")
    require(isinstance(args, dict), "Expected an arguments object")
    if mode == "browser":
        return browser(args)
    if mode == "desktop":
        return desktop(args)
    raise InvalidArguments("Unknown integration")


def main():
    try:
        require(len(sys.argv) == 2, "Specify browser or desktop")
        result = {"status": "success", "data": dispatch(sys.argv[1], json.load(sys.stdin))}
    except (InvalidArguments, json.JSONDecodeError) as exc:
        result = {"status": "invalid_arguments", "message": str(exc)}
    except ImportError:
        result = {"status": "error", "message":
                  "Optional integration dependencies are missing; see docs/browser-computer.md"}
    except Exception as exc:
        # Do not include raw browser diagnostics that may contain typed values.
        result = {"status": "error", "message":
                  f"Integration failed ({type(exc).__name__}). Check the target and local setup."}
    print(json.dumps(result))


if __name__ == "__main__":
    main()
