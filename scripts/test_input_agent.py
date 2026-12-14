"""Exercise the local mailbox and script rules without a Unity installation."""
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import Mock

from input_agent import LocalInput, drive

ROOT = Path(__file__).resolve().parents[1]


class AgentTests(unittest.TestCase):
    def test_match_script_is_ordered_and_trace_refers_to_an_earlier_request(self):
        script = ROOT / "examples/unity/PhysicsSandbox/Assets/PlayTests/Scripts/InputMatch.json"
        operations = json.loads(script.read_bytes())
        self.assertEqual([op["id"] for op in operations], list(range(1, 30)))
        self.assertEqual(operations[-1]["op"], "close")
        for op in operations:
            if op["op"] == "trace":
                self.assertLess(op["requestId"], op["id"])
                self.assertEqual(operations[op["requestId"] - 1]["op"], "set")

    def test_stale_mailbox_is_not_reused(self):
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            (folder / "ready").touch()
            (folder / "reply.json").write_text("{}")
            with self.assertRaises(RuntimeError):
                drive(LocalInput(folder), [{"id": 1, "op": "describe"}], io.StringIO())
            self.assertTrue((folder / "disconnect").is_file())
            self.assertFalse((folder / "request.json").exists())

    def test_failure_stops_batch_and_disconnects(self):
        client = Mock()
        client.send.return_value = dict(id=1, ok=False, reason="Occluded")
        with self.assertRaisesRegex(RuntimeError, "Occluded"):
            drive(client, [{"op": "click"}, {"op": "tap"}], io.StringIO())
        client.send.assert_called_once()
        client.close.assert_called_once()


if __name__ == "__main__":
    unittest.main()
