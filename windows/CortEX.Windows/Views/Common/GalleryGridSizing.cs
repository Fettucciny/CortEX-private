namespace CortEX.Views.Common;

/// Column count for the gallery cover grids (browse, favorites, library, For You): four big tiles per
/// row, fewer only when the window is too narrow for four tiles of at least MinTile px.
public static class GalleryGridSizing
{
    public const int MaxColumns = 4;
    public const double MinTile = 170;

    public static int Columns(double width, double spacing)
    {
        if (width <= 0) return MaxColumns;
        var fit = (int)Math.Floor((width + spacing) / (MinTile + spacing));
        return Math.Clamp(fit, 1, MaxColumns);
    }

    /// (columns, tile width) for the available width.
    public static (int Cols, double Width) Tile(double width, double spacing)
    {
        var cols = Columns(width, spacing);
        return (cols, Math.Floor((width - spacing * (cols - 1)) / cols) - 0.5);
    }
}
