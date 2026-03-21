namespace LipsClone.Game.UI;

public sealed class ResolutionOption
{
    public ResolutionOption(int width, int height)
    {
        Width = width;
        Height = height;
    }

    public int Width { get; }

    public int Height { get; }

    public string Label => $"{Width} x {Height}";
}
