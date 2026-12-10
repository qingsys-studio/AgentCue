using System.IO;
using System.Windows;
using System.Windows.Input;
using AgentCue.App.Services;

namespace AgentCue.App;

public partial class FeedbackWindow : Window
{
    private readonly LocalizationService _l10n;
    private readonly FeedbackClient _client;
    private readonly string _appVersion;
    private readonly string _osVersion;
    private readonly string? _userName;
    private readonly string? _authToken;
    private readonly Func<string>? _diagnosticSummary;

    public FeedbackWindow(
        LocalizationService localization,
        FeedbackClient client,
        string appVersion,
        string osVersion,
        string? userName = null,
        string? authToken = null,
        Func<string>? diagnosticSummary = null)
    {
        InitializeComponent();
        _l10n = localization;
        _client = client;
        _appVersion = appVersion;
        _osVersion = osVersion;
        _userName = userName;
        _authToken = authToken;
        _diagnosticSummary = diagnosticSummary;
        _l10n.LanguageChanged += ApplyText;
        ApplyText();
        CategoryBox.SelectedIndex = 0;
    }

    /// <summary>读取日志末尾若干行。路径不存在或读取失败时返回空字符串，不抛异常。</summary>
    public static string ReadTail(string? path, int lines)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || lines <= 0)
            {
                return string.Empty;
            }

            var all = File.ReadAllLines(path);
            var skip = Math.Max(0, all.Length - lines);
            return string.Join(Environment.NewLine, all.Skip(skip));
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _l10n.LanguageChanged -= ApplyText;
        base.OnClosed(e);
    }

    private void ApplyText()
    {
        var selected = CategoryBox.SelectedIndex;
        TitleText.Text = _l10n.Get("Feedback.WindowTitle");
        Title = TitleText.Text;
        CategoryLabel.Text = _l10n.Get("Feedback.Category");
        ContentLabel.Text = _l10n.Get("Feedback.Content");
        ContactLabel.Text = _l10n.Get("Feedback.Contact");
        DiagnosticsBox.Content = _l10n.Get("Feedback.IncludeDiagnostics");
        PreviewButton.Content = _l10n.Get("Feedback.Preview");
        CopyButton.Content = _l10n.Get("Feedback.Copy");
        SubmitButton.Content = _l10n.Get("Feedback.Submit");
        CategoryBox.Items.Clear();
        CategoryBox.Items.Add(_l10n.Get("Feedback.CategoryBug"));
        CategoryBox.Items.Add(_l10n.Get("Feedback.CategoryFeature"));
        CategoryBox.Items.Add(_l10n.Get("Feedback.CategoryUx"));
        CategoryBox.SelectedIndex = selected >= 0 ? selected : 0;
    }

    private FeedbackPayload BuildPayload()
    {
        string? summary = null;
        if (DiagnosticsBox.IsChecked == true)
        {
            try
            {
                summary = _diagnosticSummary?.Invoke();
            }
            catch (Exception)
            {
                summary = null;
            }
        }

        return new FeedbackPayload
        {
            AppVersion = _appVersion,
            OsVersion = _osVersion,
            Category = CategoryValue(CategoryBox.SelectedIndex),
            Content = ContentBox.Text ?? string.Empty,
            Contact = ContactBox.Text,
            DiagnosticSummary = summary
        };
    }

    private static string CategoryValue(int index)
    {
        return index switch
        {
            1 => "feature",
            2 => "ux",
            _ => "bug"
        };
    }

    private string? CurrentPreview()
    {
        if (string.IsNullOrWhiteSpace(ContentBox.Text))
        {
            return null;
        }

        return FeedbackClient.BuildSanitizedText(BuildPayload(), _userName, _authToken);
    }

    private void OnPreviewClick(object sender, RoutedEventArgs e)
    {
        var text = CurrentPreview();
        if (text is null)
        {
            StatusText.Text = _l10n.Get("Feedback.PreviewEmpty");
            PreviewBox.Visibility = Visibility.Collapsed;
            return;
        }

        PreviewBox.Text = text;
        PreviewBox.Visibility = Visibility.Visible;
        StatusText.Text = string.Empty;
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        var text = CurrentPreview();
        if (text is null)
        {
            StatusText.Text = _l10n.Get("Feedback.PreviewEmpty");
            return;
        }

        try
        {
            Clipboard.SetText(text);
            StatusText.Text = _l10n.Get("Feedback.Copied");
        }
        catch (Exception)
        {
            StatusText.Text = _l10n.Get("Feedback.SubmitFailed").Replace("{0}", "clipboard", StringComparison.Ordinal);
        }
    }

    private async void OnSubmitClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ContentBox.Text))
        {
            StatusText.Text = _l10n.Get("Feedback.PreviewEmpty");
            return;
        }

        SubmitButton.IsEnabled = false;
        try
        {
            var result = await _client.SubmitAsync(BuildPayload(), _userName, _authToken).ConfigureAwait(true);
            StatusText.Text = result.Succeeded
                ? _l10n.Get("Feedback.SubmitOk")
                : _l10n.Format("Feedback.SubmitFailed", result.Reason ?? string.Empty);
        }
        catch (Exception ex)
        {
            StatusText.Text = _l10n.Format("Feedback.SubmitFailed", ex.GetType().Name);
        }
        finally
        {
            SubmitButton.IsEnabled = true;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // 鼠标已松开时 DragMove 会抛，忽略即可。
            }
        }
    }
}
