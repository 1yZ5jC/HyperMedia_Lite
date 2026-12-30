using System;
using HyperMedia_Lite.Helpers;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace HyperMedia_Lite.Services
{
    /// <summary>主页卡片缩略图形状。</summary>
    public enum HomeThumbnailShape
    {
        Rectangle, // 长方形（4:3，64×48）
        Square     // 正方形（48×48，默认）
    }

    /// <summary>主页卡片图片在缩略图容器内的填充方式。</summary>
    public enum HomeThumbnailFit
    {
        Crop, // 裁剪填满容器（默认）
        Fit   // 保留原始比例，完整显示、不裁剪
    }

    /// <summary>
    /// 主页缩略图设置（持久化到 LocalSettings）：
    /// 容器形状（默认正方形，可切换 4:3 长方形）与图片填充方式（裁剪填满 / 保留原始比例）。
    /// 以 App.xaml 资源 HomeThumbSettings 的形式暴露绑定属性，
    /// 主页卡片模板通过 {Binding Source={StaticResource HomeThumbSettings}} 实时响应切换；
    /// 占位首字母与缩略图共用同一个尺寸容器，因此两种形状下都会在对应区域内居中。
    /// </summary>
    public sealed class HomeThumbnailSettings : BindableBase
    {
        // 键名带版本后缀：旧版设置页会在打开设置时把当时的默认值（Rectangle）无条件写入旧键，
        // 导致新默认值（Square）永远被旧数据覆盖；换新键使旧污染数据失效，默认立即生效。
        private const string ShapeKey = "HomeThumbnailShape.v2";
        private const string FitKey = "HomeThumbnailFit";

        private const double RectWidth = 64;
        private const double RectHeight = 48;
        private const double RectColumnWidth = 68; // 64 缩略图 + 4 间距
        private const double SquareSize = 48;
        private const double SquareColumnWidth = 52; // 48 缩略图 + 4 间距

        private static HomeThumbnailSettings _instance;

        private HomeThumbnailShape _shape = HomeThumbnailShape.Square;
        private HomeThumbnailFit _fit = HomeThumbnailFit.Crop;

        public HomeThumbnailSettings()
        {
            _instance = this;
            _shape = Shape;
            _fit = Fit;
        }

        public static HomeThumbnailShape Shape
        {
            get
            {
                try
                {
                    if (ApplicationData.Current.LocalSettings.Values.TryGetValue(ShapeKey, out object raw)
                        && raw is string text
                        && Enum.TryParse(text, out HomeThumbnailShape parsed))
                    {
                        return parsed;
                    }
                }
                catch { }
                return HomeThumbnailShape.Square;
            }
            set
            {
                try { ApplicationData.Current.LocalSettings.Values[ShapeKey] = value.ToString(); }
                catch { }
                _instance?.OnShapeChanged();
            }
        }

        public static HomeThumbnailFit Fit
        {
            get
            {
                try
                {
                    if (ApplicationData.Current.LocalSettings.Values.TryGetValue(FitKey, out object raw)
                        && raw is string text
                        && Enum.TryParse(text, out HomeThumbnailFit parsed))
                    {
                        return parsed;
                    }
                }
                catch { }
                return HomeThumbnailFit.Crop;
            }
            set
            {
                try { ApplicationData.Current.LocalSettings.Values[FitKey] = value.ToString(); }
                catch { }
                _instance?.OnFitChanged();
            }
        }

        public bool IsRectangle => _shape == HomeThumbnailShape.Rectangle;

        public double ThumbWidth => IsRectangle ? RectWidth : SquareSize;

        public double ThumbHeight => IsRectangle ? RectHeight : SquareSize;

        public GridLength ThumbColumnWidth =>
            new GridLength(IsRectangle ? RectColumnWidth : SquareColumnWidth);

        /// <summary>图片拉伸方式：裁剪填满（UniformToFill）或保留原始比例（Uniform）。</summary>
        public Stretch ImageStretch =>
            _fit == HomeThumbnailFit.Fit ? Stretch.Uniform : Stretch.UniformToFill;

        private void OnShapeChanged()
        {
            _shape = Shape;
            OnPropertyChanged(nameof(IsRectangle));
            OnPropertyChanged(nameof(ThumbWidth));
            OnPropertyChanged(nameof(ThumbHeight));
            OnPropertyChanged(nameof(ThumbColumnWidth));
        }

        private void OnFitChanged()
        {
            _fit = Fit;
            OnPropertyChanged(nameof(ImageStretch));
        }
    }
}
