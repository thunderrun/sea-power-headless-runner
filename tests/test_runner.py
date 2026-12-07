import unittest

from runner import MAX_ACKS_WITHOUT_PROGRESS, advance


def step(reason, clock):
    return {"reason": reason, "status": {"elapsed_seconds": clock}}


def ack(reason, clock, accepted=True, ended=False):
    return {"acknowledged": accepted, "reason": reason,
            "status": {"elapsed_seconds": clock, "mission_ended": ended}}


class ScriptedMailbox:
    def __init__(self, *replies):
        self.replies = iter(replies)
        self.calls = []

    def request(self, op, **params):
        self.calls.append((op, params))
        return next(self.replies)


class ScenarioClockTests(unittest.TestCase):
    def observe(self, mailbox, opt_in=True):
        return advance(mailbox, {"elapsed_seconds": 10}, 5, 5, 1, ack_messages=opt_in)

    def test_partial_step_and_ack_count_toward_original_target(self):
        game = ScriptedMailbox(step("message_pause", 12), ack("native_message", 12.25),
                               step("target_reached", 15.125))
        events = list(self.observe(game))
        self.assertEqual([event["op"] for event in events], ["step", "ack", "step"])
        self.assertEqual([body["seconds"] for op, body in game.calls if op == "step"], [5, 2.75])

    def test_default_leaves_message_paused(self):
        game = ScriptedMailbox(step("message_pause", 11))
        with self.assertRaisesRegex(RuntimeError, "message_pause"):
            list(self.observe(game, opt_in=False))
        self.assertEqual(len(game.calls), 1)

    def test_repeated_notices_without_clock_progress_are_bounded(self):
        game = ScriptedMailbox(*([step("message_pause", 10), ack("message_flags", 10)]
                                 * MAX_ACKS_WITHOUT_PROGRESS), step("message_pause", 10))
        with self.assertRaisesRegex(RuntimeError, "without clock progress"):
            list(self.observe(game))
        self.assertEqual(sum(op == "ack" for op, _ in game.calls), MAX_ACKS_WITHOUT_PROGRESS)

    def test_mission_end_prevents_another_step(self):
        game = ScriptedMailbox(step("message_pause", 11),
                               ack("mission_ended", 11, accepted=False, ended=True))
        self.assertEqual([event["op"] for event in self.observe(game)], ["step", "ack"])
        game = ScriptedMailbox(step("mission_ended", 11))
        self.assertEqual([event["op"] for event in self.observe(game)], ["step"])

    def test_multi_action_prompt_stops_the_run(self):
        game = ScriptedMailbox(step("message_pause", 11), ack("choice_required", 11, accepted=False))
        with self.assertRaisesRegex(RuntimeError, "choice_required"):
            list(self.observe(game))
        self.assertEqual([op for op, _ in game.calls], ["step", "ack"])


if __name__ == "__main__":
    unittest.main()
