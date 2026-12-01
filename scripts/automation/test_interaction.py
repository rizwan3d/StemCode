import unittest
from unittest.mock import patch
import interaction


class ValidationTests(unittest.TestCase):
    def test_browser_accepts_ordered_actions(self):
        url, actions, screenshot = interaction.browser_args({
            "url": "https://example.org", "actions": [
                {"action": "fill", "selector": "#query", "text": "hello"},
                {"action": "click", "selector": "#search"}], "screenshot": True})
        self.assertEqual(url, "https://example.org")
        self.assertEqual(len(actions), 2)
        self.assertTrue(screenshot)

    def test_browser_rejects_unsafe_or_invalid_requests(self):
        for args in [
            {"url": "file:///etc/passwd"},
            {"url": "https://name:secret@example.org"},
            {"url": "https://example.org", "actions": [{"action": "eval"}]},
            {"url": "https://example.org", "actions": [{"action": "click"}]},
            {"url": "https://example.org", "actions": [None]},
            {"url": "https://example.org", "screenshot": "true"},
            {"url": "https://example.org", "actions": [
                {"action": "press", "selector": "#q", "key": "Control+a"}]},
        ]:
            with self.subTest(args=args), self.assertRaises(interaction.InvalidArguments):
                interaction.browser_args(args)

    def test_origin_normalizes_default_port(self):
        self.assertEqual(interaction.origin("https://example.org"),
                         interaction.origin("https://example.org:443/test"))
        self.assertNotEqual(interaction.origin("https://example.org"),
                            interaction.origin("http://example.org"))

    def test_desktop_validation(self):
        self.assertEqual(interaction.desktop_args({"action": "click", "x": 1, "y": 2}), "click")
        for args in [{"action": "click", "x": True, "y": 2},
                     {"action": "scroll", "amount": 100},
                     {"action": "type", "text": "one\ntwo"},
                     {"action": "press", "key": "win"},
                     {"action": "screenshot", "path": "/tmp/other"}]:
            with self.subTest(args=args), self.assertRaises(interaction.InvalidArguments):
                interaction.desktop_args(args)

    def test_desktop_decline_blocks_action(self):
        with patch.dict("sys.modules", {"pyautogui": unittest.mock.MagicMock()}):
            import pyautogui
            with patch.object(interaction, "confirm_desktop", return_value=False):
                with self.assertRaises(RuntimeError):
                    interaction.desktop({"action": "press", "key": "enter"})
                pyautogui.press.assert_not_called()

    def test_dispatch_rejects_invalid_envelope(self):
        with self.assertRaises(interaction.InvalidArguments):
            interaction.dispatch("browser", {"arguments": []})


if __name__ == "__main__":
    unittest.main()
