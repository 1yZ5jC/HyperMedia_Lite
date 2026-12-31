using System;
using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace HyperMedia_Lite.Controls
{
    /// <summary>
    /// 紧凑自动换行面板：字块从左到右紧密排列，超出可用宽度时换到下一行。
    /// 用于逐字歌词，避免出现 ItemsWrapGrid 的均匀拉伸空隙。
    /// CenterRows 为 true 时每一行整体在可用宽度内水平居中（宽屏歌词）。
    /// </summary>
    public sealed class WordWrapPanel : Panel
    {
        public static readonly DependencyProperty CenterRowsProperty =
            DependencyProperty.Register(
                nameof(CenterRows), typeof(bool), typeof(WordWrapPanel),
                new PropertyMetadata(false, OnLayoutPropertyChanged));

        public bool CenterRows
        {
            get => (bool)GetValue(CenterRowsProperty);
            set => SetValue(CenterRowsProperty, value);
        }

        private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            (d as WordWrapPanel)?.InvalidateMeasure();
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            double maxWidth = 0;
            double totalHeight = 0;
            double rowWidth = 0;
            double rowHeight = 0;
            double limit = double.IsInfinity(availableSize.Width)
                ? double.MaxValue
                : Math.Max(0, availableSize.Width);

            foreach (UIElement child in Children)
            {
                child.Measure(new Size(limit, availableSize.Height));
                Size desired = child.DesiredSize;

                if (rowWidth > 0 && rowWidth + desired.Width > limit)
                {
                    maxWidth = Math.Max(maxWidth, rowWidth);
                    totalHeight += rowHeight;
                    rowWidth = 0;
                    rowHeight = 0;
                }

                rowWidth += desired.Width;
                rowHeight = Math.Max(rowHeight, desired.Height);
            }

            maxWidth = Math.Max(maxWidth, rowWidth);
            totalHeight += rowHeight;

            if (double.IsInfinity(availableSize.Width))
            {
                return new Size(maxWidth, totalHeight);
            }
            return new Size(Math.Min(maxWidth, availableSize.Width), totalHeight);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            double limit = Math.Max(0, finalSize.Width);
            double y = 0;
            int index = 0;
            int count = Children.Count;

            while (index < count)
            {
                // 先按最终宽度分出当前行：与 MeasureOverride 使用同一套换行规则，
                // 居中时再把整行按最终宽度计算偏移，避免逐块居中导致与测量结果不一致。
                int rowStart = index;
                double rowWidth = 0;
                double rowHeight = 0;
                while (index < count)
                {
                    Size desired = Children[index].DesiredSize;
                    if (rowWidth > 0 && rowWidth + desired.Width > limit)
                    {
                        break;
                    }
                    rowWidth += desired.Width;
                    rowHeight = Math.Max(rowHeight, desired.Height);
                    index++;
                }

                double x = CenterRows ? Math.Max(0, (limit - rowWidth) / 2) : 0;
                for (int i = rowStart; i < index; i++)
                {
                    Size desired = Children[i].DesiredSize;
                    Children[i].Arrange(new Rect(x, y, desired.Width, desired.Height));
                    x += desired.Width;
                }
                y += rowHeight;
            }

            return finalSize;
        }
    }
}
