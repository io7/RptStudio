namespace RptStudio.VisualStudio;

// Mirrors ControlRecord.SetBounds for the Visual Studio host precheck and drag clamping.
internal static class ShapeEndpointRules
{
    internal static (long X, long Y, int MaxX, int MaxY) At(
        string kind, bool verticalBoundsReadOnly,
        (int Left, int Top, int Width, int Height) original,
        (int Left, int Top, int Width, int Height) current,
        int endpointX, int endpointY, bool reversedWidth, int? maxX, int? maxY)
    {
        int limitX = maxX ?? short.MaxValue;
        int limitY = maxY ?? short.MaxValue;
        var (left, top, width, height) = current;
        bool line = kind == "Line";
        bool resized = width != original.Width || height != original.Height;
        // Moves preserve diagonal and zero-size records, including their stored endpoints.
        bool preserveMove = !resized && (
            line && width != 0 && (height != 0 || verticalBoundsReadOnly) ||
            width == 0 && height == 0);
        if (preserveMove)
            return ((long)endpointX + left - original.Left, (long)endpointY + top - original.Top, limitX, limitY);
        // In a single section the engine writes positive sizes from the new origin.
        // A diagonal stores its width separately and keeps right equal to left.
        if (!verticalBoundsReadOnly)
        {
            bool diagonal = line && width != 0 && height != 0;
            long right = diagonal ? left : (long)left + width;
            return (right, (long)top + height, limitX, limitY);
        }
        // A span keeps its destination section and bottom offset.
        long spanRight = line
            ? left
            : (long)endpointX + left - original.Left + (reversedWidth ? -1L : 1L) * ((long)width - original.Width);
        return (spanRight, endpointY, limitX, limitY);
    }

    internal static string? Validate((long X, long Y, int MaxX, int MaxY) end)
    {
        if (end.X < 0 || end.X > end.MaxX || end.Y < 0 || end.Y > end.MaxY)
            return $"The shape endpoint must stay between 0 and {end.MaxX:N0} twips horizontally and 0 and {end.MaxY:N0} twips vertically.";
        return null;
    }
}
