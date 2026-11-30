using Engine.Models.Boards;
using Engine.Models.Enums;
using Engine.Services;

namespace TuningCommon.Data
{
    public static class PositionHash
    {
        public static int EnPassantFile(MoveHistoryService history)
        {
            var last = history.GetPly() < 0 ? null : history.GetLastMove();
            if (last == null) return 8;
            bool pawn = last.Piece == Pieces.WhitePawn || last.Piece == Pieces.BlackPawn;
            return pawn && Math.Abs(last.To - last.From) == 16 ? last.To & 7 : 8;
        }

        public static ulong Compute(Board board, byte castle, bool whiteToMove, int enPassantFile) =>
            Mix(board, 0xcbf29ce484222325UL ^ castle ^ ((ulong)enPassantFile << 8) ^ (whiteToMove ? 0x9E3779B97F4A7C15UL : 0UL));

        // Key of exactly what the Texel dataset stores (pieces, castle rights, phase).
        // Side to move and en passant do not change the static evaluation, so they must not split identical rows.
        public static ulong ComputeFeatures(Board board, byte castle, byte phase) =>
            Mix(board, 0xcbf29ce484222325UL ^ castle ^ ((ulong)phase << 8));

        private static ulong Mix(Board board, ulong hash)
        {
            for (byte p = 0; p < 12; p++)
            {
                hash = (hash ^ board.GetPieceBits(p)) * 0x100000001b3UL;
                hash ^= hash >> 29;
                hash *= 0xbf58476d1ce4e5b9UL;
            }

            return hash;
        }
    }
}
