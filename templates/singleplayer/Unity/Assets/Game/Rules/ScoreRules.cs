#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Core;

namespace ClickGame
{
    public sealed class Click { }

    public sealed class ScoreRules : IGameSimulation<Click, int, int>
    {
        private int _score;

        public ScoreRules(int score) { _score = score; }

        public CommandResult Execute(Click command, DeterministicRandom random)
        {
            long next = (long)_score + 1;
            if (next > int.MaxValue)
            {
                return CommandResult.Rejected("ScoreLimit");
            }
            _score = (int)next;
            return CommandResult.Accepted();
        }

        public IReadOnlyList<GameEvent> Advance(StepContext context) => Array.Empty<GameEvent>();
        public int GetState() => _score;
        public int ExportState() => _score;
        public void Dispose() { }
    }
}
