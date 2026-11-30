using System.Globalization;

namespace UiDemo;

/// <summary>
/// The input matrix's cells (the Tests tab's <c>TestMatrix</c>): each cell's text and number, with each row's, each
/// column's and the whole total kept as a cell changes, so an edit costs the same at any size. A cell whose text is not a
/// number counts 0 and is invalid.
/// </summary>
/// <remarks>
/// Decimal, so totals kept by adding each change's difference stay equal to a fresh sum. A cell is at most
/// <see cref="Largest"/> in size, so the 10^8 cells of the largest grid cannot overflow a total.
/// </remarks>
public sealed class NumberMatrix
{
    public const decimal Largest = 1_000_000_000_000m;

    private readonly string[] _texts;
    private readonly decimal[] _values, _rowTotals, _columnTotals;
    private readonly bool[] _invalid;
    private readonly Action[] _rowWatchers, _columnWatchers;
    private Action _totalWatchers;

    public NumberMatrix(int rows, int columns)
    {
        (Rows, Columns) = (rows, columns);
        _texts = new string[rows * columns];
        Array.Fill(_texts, "");
        _values = new decimal[rows * columns];
        _invalid = new bool[rows * columns];
        _rowTotals = new decimal[rows];
        _columnTotals = new decimal[columns];
        _rowWatchers = new Action[rows];
        _columnWatchers = new Action[columns];
    }

    public int Rows { get; }
    public int Columns { get; }

    /// <summary>Counts fills and clears, which change every cell at once.</summary>
    public int Version { get; private set; }

    public decimal Total { get; private set; }
    public int InvalidCount { get; private set; }

    public string Text(int row, int column) => _texts[row * Columns + column];
    public bool IsInvalid(int row, int column) => _invalid[row * Columns + column];
    public decimal RowTotal(int row) => _rowTotals[row];
    public decimal ColumnTotal(int column) => _columnTotals[column];

    /// <summary>
    /// Runs <paramref name="changed"/> when row <paramref name="row"/>'s total changes, else column
    /// <paramref name="column"/>'s, else (both -1) the total or the count of invalid cells; not for a fill or a clear.
    /// </summary>
    public void Watch(int row, int column, Action changed)
    {
        if (row >= 0)
            _rowWatchers[row] = changed;
        else if (column >= 0)
            _columnWatchers[column] = changed;
        else
            _totalWatchers += changed;
    }

    /// <summary>Sets a cell's text and the totals it is in; returns whether the cell turned valid or invalid.</summary>
    public bool Set(int row, int column, string text)
    {
        int cell = row * Columns + column;
        bool invalid = !TryRead(text, out decimal value), flipped = invalid != _invalid[cell];
        decimal difference = value - _values[cell];
        (_texts[cell], _values[cell], _invalid[cell]) = (text, value, invalid);
        if (flipped)
            InvalidCount += invalid ? 1 : -1;
        if (difference != 0)
        {
            _rowTotals[row] += difference;
            _columnTotals[column] += difference;
            Total += difference;
            _rowWatchers[row]?.Invoke();
            _columnWatchers[column]?.Invoke();
        }
        if (difference != 0 || flipped)
            _totalWatchers?.Invoke();
        return flipped;
    }

    /// <summary>
    /// A cell's number: empty or blank is 0; otherwise as the invariant culture writes it (a sign, a decimal point, an
    /// exponent; no group separators), at most <see cref="Largest"/> either way.
    /// </summary>
    public static bool TryRead(string text, out decimal value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && Math.Abs(value) <= Largest)
            return true;
        value = 0;
        return false;
    }

    /// <summary>Every cell a whole number from 0 to 99.</summary>
    public void Fill(Random random)
    {
        for (int cell = 0; cell < _values.Length; cell++)
        {
            int value = random.Next(100);
            (_values[cell], _texts[cell], _invalid[cell]) = (value, value.ToString(CultureInfo.InvariantCulture), false);
        }
        Sum();
    }

    public void Clear()
    {
        Array.Fill(_texts, "");
        Array.Clear(_values);
        Array.Clear(_invalid);
        Sum();
    }

    private void Sum()
    {
        Array.Clear(_rowTotals);
        Array.Clear(_columnTotals);
        Total = 0;
        for (int row = 0; row < Rows; row++)
        {
            for (int column = 0; column < Columns; column++)
            {
                decimal value = _values[row * Columns + column];
                _rowTotals[row] += value;
                _columnTotals[column] += value;
            }
            Total += _rowTotals[row];
        }
        InvalidCount = 0;
        Version++;
    }

    public static string Format(decimal value) => value.ToString("#,0.##########", CultureInfo.InvariantCulture);
}
