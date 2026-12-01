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
            _score = checked(_score + 1);
            return CommandResult.Accepted();
        }

        public IReadOnlyList<GameEvent> Advance(StepContext context) => Array.Empty<GameEvent>();
        public int GetState() => _score;
        public int ExportState() => _score;
        public void Dispose() { }
    }
}
