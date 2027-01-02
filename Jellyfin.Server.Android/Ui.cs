using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using Orientation = Android.Widget.Orientation;

namespace Jellyfin.Server.Android;

/// <summary>
/// The app's visual building blocks.
/// </summary>
internal sealed class Ui(Context context)
{
    public static readonly Color Background = Color.ParseColor("#101114");
    public static readonly Color Card = Color.ParseColor("#1A1C21");
    public static readonly Color Raised = Color.ParseColor("#282B33");
    public static readonly Color TextPrimary = Color.ParseColor("#F2F4F7");
    public static readonly Color TextSecondary = Color.ParseColor("#A3ABB8");
    public static readonly Color Purple = Color.ParseColor("#8B4FB0");
    public static readonly Color Blue = Color.ParseColor("#007FAD");
    public static readonly Color Accent = Color.ParseColor("#4CC2EE");
    public static readonly Color Success = Color.ParseColor("#4ADE80");
    public static readonly Color Warning = Color.ParseColor("#FBBF24");
    public static readonly Color Error = Color.ParseColor("#F87171");

    public enum ButtonKind
    {
        Primary,
        Tonal,
        Text
    }

    public int Dp(float value) => (int)Math.Round(value * context.Resources!.DisplayMetrics!.Density);

    public static LinearLayout.LayoutParams Fill(int top = 0, int height = ViewGroup.LayoutParams.WrapContent)
        => new(ViewGroup.LayoutParams.MatchParent, height) { TopMargin = top };

    public static LinearLayout.LayoutParams Weighted(int start = 0)
        => new(0, ViewGroup.LayoutParams.WrapContent, 1f) { MarginStart = start };

    public LinearLayout Column()
        => new(context) { Orientation = Orientation.Vertical };

    public LinearLayout Row()
    {
        var row = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        return row;
    }

    public LinearLayout CardColumn(int padding = 20)
    {
        var card = Column();
        card.SetPadding(Dp(padding), Dp(padding), Dp(padding), Dp(padding));
        card.Background = Rounded(Card, 24);
        card.ClipToOutline = true;
        return card;
    }

    public TextView Text(string text, float size, Color color, bool medium = false)
    {
        var view = new TextView(context) { Text = text, TextSize = size };
        view.SetTextColor(color);
        if (medium)
        {
            view.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Normal), TypefaceStyle.Normal);
        }

        return view;
    }

    public ImageView Icon(int resource, Color color, int size = 24)
    {
        var view = new ImageView(context)
        {
            LayoutParameters = new LinearLayout.LayoutParams(Dp(size), Dp(size)),
            ImportantForAccessibility = ImportantForAccessibility.No
        };
        view.SetImageResource(resource);
        view.ImageTintList = ColorStateList.ValueOf(color);
        return view;
    }

    public ImageButton IconButton(int resource, string description, Action onClick)
    {
        var button = new ImageButton(context)
        {
            ContentDescription = description,
            TooltipText = description,
            LayoutParameters = new LinearLayout.LayoutParams(Dp(48), Dp(48)),
            Background = Rippled(null, Rounded(Color.White, 24))
        };
        button.SetImageResource(resource);
        button.ImageTintList = ColorStateList.ValueOf(TextSecondary);
        button.Click += (_, _) => onClick();
        return button;
    }

    public Button Button(string text, int icon, ButtonKind kind, Action onClick)
    {
        var button = new Button(context) { TextSize = 15, StateListAnimator = null };
        button.SetAllCaps(false);
        button.SetIncludeFontPadding(false);
        button.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Normal), TypefaceStyle.Normal);
        button.SetMinHeight(Dp(52));
        button.SetMinimumHeight(Dp(52));
        button.SetPadding(Dp(20), 0, Dp(20), 0);
        button.Click += (_, _) => onClick();
        StyleButton(button, text, icon, kind);
        return button;
    }

    public void StyleButton(Button button, string text, int icon, ButtonKind kind)
    {
        var color = kind == ButtonKind.Text ? Accent : TextPrimary;
        button.Text = text;
        button.SetTextColor(color);
        Drawable? content = kind switch
        {
            ButtonKind.Primary => Gradient(26),
            ButtonKind.Tonal => Rounded(Raised, 26),
            _ => null
        };
        button.Background = Rippled(content, Rounded(Color.White, 26));

        // Drawn as part of the text, so that icon and label stay centered together.
        var drawable = context.GetDrawable(icon)!.Mutate();
        drawable.SetTint(color);
        // Shifted down a little, because letters sit below the center of their line.
        drawable.SetBounds(0, Dp(2), Dp(20), Dp(22));
        var label = new global::Android.Text.SpannableString("\u00A0  " + text);
        label.SetSpan(new global::Android.Text.Style.ImageSpan(drawable, global::Android.Text.Style.SpanAlign.Center), 0, 1, global::Android.Text.SpanTypes.ExclusiveExclusive);
        button.TextFormatted = label;
        button.ContentDescription = text;
    }

    public static void SetEnabled(View view, bool enabled)
    {
        view.Enabled = enabled;
        view.Alpha = enabled ? 1f : 0.4f;
    }

    public GradientDrawable Rounded(Color color, int radius)
    {
        var drawable = new GradientDrawable();
        drawable.SetColor(color);
        drawable.SetCornerRadius(Dp(radius));
        return drawable;
    }

    public static RippleDrawable Rippled(Drawable? content, Drawable mask)
        => new(ColorStateList.ValueOf(Color.Argb(50, 255, 255, 255)), content, mask);

    private GradientDrawable Gradient(int radius)
    {
        var drawable = new GradientDrawable(GradientDrawable.Orientation.LeftRight, [Purple.ToArgb(), Blue.ToArgb()]);
        drawable.SetCornerRadius(Dp(radius));
        return drawable;
    }
}
