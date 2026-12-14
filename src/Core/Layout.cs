namespace Ddc;

public readonly record struct Bounds(int X, int Y, int Width, int Height);

public readonly record struct GridSize(int Columns, int Rows)
{
    public static readonly GridSize[] Presets =
    [
        new(1, 1),
        new(2, 1),
        new(1, 2),
        new(2, 2),
        new(3, 2),
        new(2, 3),
        new(3, 3),
    ];
    public int Count => Columns * Rows;

    public override string ToString() => $"{Columns} × {Rows}";

    public Bounds Tile(Bounds screen, int slot)
    {
        if (
            !Presets.Contains(this)
            || slot < 0
            || slot >= Count
            || screen.Width < Columns
            || screen.Height < Rows
        )
            throw new ArgumentOutOfRangeException(nameof(slot));
        int col = slot % Columns,
            row = slot / Columns;
        static int Edge(int i, int extent, int count) => (int)((long)i * extent / count);
        int x = Edge(col, screen.Width, Columns),
            y = Edge(row, screen.Height, Rows);
        return new(
            screen.X + x,
            screen.Y + y,
            Edge(col + 1, screen.Width, Columns) - x,
            Edge(row + 1, screen.Height, Rows) - y
        );
    }

    public static GridSize Suggest(Bounds b, double? inches) =>
        inches >= 80 && b.Width >= 3840 && b.Height >= 2160 ? new(3, 3) : new(2, 2);
}

public sealed class RetryBudget
{
    static readonly int[] Seconds = [5, 15, 30, 60, 120];
    public int Attempts { get; private set; }

    public TimeSpan? Next()
    {
        if (Attempts >= Seconds.Length)
            return null;
        return TimeSpan.FromSeconds(Seconds[Attempts++] * (0.8 + 0.4 * Random.Shared.NextDouble()));
    }

    public void Reset() => Attempts = 0;
}
