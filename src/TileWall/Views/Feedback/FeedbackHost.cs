using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace TileWall.Views;

/// <summary>Places cards inside an existing viewport without taking space from its content.</summary>
internal sealed class FeedbackHost : Panel
{
    private const double CardWidth = 392;
    private const double EdgeInset = 16;
    private const double BottomInset = 24;
    private const double Gap = 8;

    internal FeedbackHost(params StatusOverlay[] cards)
    {
        foreach (var card in cards) Children.Add(card);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var cardSpace = CardSpace(availableSize);
        foreach (var card in Children.OfType<StatusOverlay>())
            card.Measure(cardSpace);
        return default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var cardSpace = CardSpace(finalSize);
        var bottom = Math.Max(0, finalSize.Height - BottomInset);
        var remaining = cardSpace.Height;
        var left = (finalSize.Width - cardSpace.Width) / 2;
        var placed = false;
        var queued = false;
        foreach (var card in Children.OfType<StatusOverlay>().OrderByDescending(card => card.PresentationOrder))
        {
            card.Measure(cardSpace);
            var height = card.DesiredSize.Height;
            if (!card.NeedsSlot || height <= 0 || cardSpace.Width <= 0 || remaining <= 0 ||
                queued || placed && height > remaining)
            {
                if (card.NeedsSlot) queued = true;
                card.SetPresented(false);
                card.Arrange(new Rect(left, bottom, 0, 0));
                continue;
            }

            height = Math.Min(height, remaining);
            card.Arrange(new Rect(left, bottom - height, cardSpace.Width, height));
            card.SetPresented(true);
            bottom -= height + Gap;
            remaining -= height + Gap;
            placed = true;
        }
        return finalSize;
    }

    private static Size CardSpace(Size available) => new(
        Math.Min(CardWidth, Math.Max(0, available.Width - 2 * EdgeInset)),
        Math.Max(0, available.Height - EdgeInset - BottomInset));
}
