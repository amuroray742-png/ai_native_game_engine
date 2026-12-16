using AiNative.Save;

namespace SaveAcceptance
{
    [SaveContract("progress", 2, SaveScope.Point)]
    public sealed class SaveSample
    {
        [SaveField("score", FieldAccess.Editable, Min = 0, Max = 999, FormerName = "points")]
        public int Score { get; set; }
        public int Transient { get; set; }
    }
}
