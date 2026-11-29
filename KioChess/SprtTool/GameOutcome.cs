namespace SprtTool;

internal sealed record GameOutcome(double WhiteScore, string Reason, int Plies, string Moves, bool Forfeit = false);
