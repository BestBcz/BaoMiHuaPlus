using System.Globalization;
using BaoMiHuaPlus.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace BaoMiHuaPlus.Helpers;

// Owned by one viewing. Never hold the flyout, the player or a persisted rule here.
internal sealed class SkipDraft
{
    internal string? ScopeKey { get; set; }
    internal Dictionary<string, string[]> Fields { get; } = new();

    internal void Reset()
    {
        ScopeKey = null;
        Fields.Clear();
    }
}

internal static class SmartSkipEditor
{
    public static void Open(FrameworkElement anchor, string? seasonKey, string itemKey, bool series, SkipDraft draft,
        SkipRule? suggestion, Func<double> getPosition, double duration, Func<bool> isCurrent, Action closed)
    {
        DispatcherQueueTimer? timer = null;
        Flyout? flyout = null;
        bool finished = false;

        void Finish()
        {
            if (finished) return;
            finished = true;
            if (timer != null)
            {
                timer.Stop();
                timer.Tick -= Observe;
            }
            try { closed(); }
            catch (Exception ex) { ModLog.Error("Smart skip editor close callback failed", ex); }
        }

        void Dismiss()
        {
            try { flyout?.Hide(); }
            catch (Exception ex)
            {
                ModLog.Error("Smart skip flyout could not close", ex);
                Finish();
            }
        }

        bool StillCurrent()
        {
            if (finished) return false;
            try
            {
                if (anchor.XamlRoot != null && isCurrent()) return true;
            }
            catch (Exception ex) { ModLog.Error("Smart skip session check failed", ex); }
            Dismiss();
            Finish();
            return false;
        }

        void Observe(DispatcherQueueTimer sender, object args) => StillCurrent();

        try
        {
            if (!StillCurrent()) return;
            if (string.IsNullOrWhiteSpace(itemKey) || !double.IsFinite(duration) || duration <= SmartSkipResolver.TailSeconds)
            {
                Finish();
                return;
            }
            flyout = new Flyout();
            flyout.Content = CreatePanel(anchor, seasonKey, itemKey, series, draft, suggestion, getPosition, duration,
                StillCurrent, Dismiss, out var remember);
            flyout.Closed += (_, _) =>
            {
                try
                {
                    if (!finished && isCurrent()) remember();
                }
                catch (Exception ex) { ModLog.Error("Could not retain smart skip draft", ex); }
                finally { Finish(); }
            };
            timer = anchor.DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(500);
            timer.Tick += Observe;
            timer.Start();
            flyout.ShowAt(anchor);
        }
        catch (Exception ex)
        {
            ModLog.Error("Could not open smart skip editor", ex);
            Finish();
        }
    }

    private static FrameworkElement CreatePanel(FrameworkElement anchor, string? seasonKey, string itemKey, bool series,
        SkipDraft draft, SkipRule? suggestion, Func<double> getPosition, double duration, Func<bool> stillCurrent,
        Action dismiss, out Action remember)
    {
        const int tail = SmartSkipResolver.TailSeconds;
        bool hasSeason = series && !string.IsNullOrWhiteSpace(seasonKey);
        string key = hasSeason && draft.ScopeKey == seasonKey ? seasonKey! : itemKey;
        var cfg = ModConfig.Current;
        var itemRule = cfg.SmartSkip.GetRule(itemKey);
        var seasonRule = hasSeason ? cfg.SmartSkip.GetRule(seasonKey!) : null;
        var body = new StackPanel
        {
            Spacing = 8, Width = Math.Clamp(anchor.XamlRoot.Size.Width - 70, 240, 280),
            RequestedTheme = anchor.ActualTheme
        };
        var title = new Grid();
        title.Children.Add(new TextBlock
        {
            Text = "片头片尾标记", FontSize = 16, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        var scope = new ComboBox { HorizontalAlignment = HorizontalAlignment.Right, IsEnabled = hasSeason };
        AutomationProperties.SetName(scope, "标记适用范围");
        scope.Items.Add(series ? "仅本集" : "仅此片");
        if (hasSeason) scope.Items.Add("本季");
        scope.SelectedIndex = key == seasonKey ? 1 : 0;
        title.Children.Add(scope);
        body.Children.Add(title);

        var status = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var clear = new Button();
        var save = new Button { Content = "保存" };
        if (UpdateUiHelper.TryGetThemeStyle("AccentButtonStyle") is { } accent) save.Style = accent;
        var cancel = new Button { Content = "取消" };
        bool discardDraft = false;
        void EndEdit()
        {
            discardDraft = true;
            draft.Reset();
            dismiss();
        }
        cancel.Click += (_, _) => EndEdit();

        // Commit exact integer text, including the field still holding keyboard focus.
        var fields = new TextBox[4];
        string[] labels = ["片头开始", "片头结束", "片尾开始", "片尾结束"];
        for (int i = 0; i < fields.Length; i++)
        {
            int index = i;
            if (i == 0 || i == 2)
            {
                body.Children.Add(new TextBlock
                {
                    Text = i == 0 ? "片头 · 已播放秒数" : "片尾 · 剩余秒数",
                    FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0)
                });
            }
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock
            {
                Text = i % 2 == 0 ? "开始" : "结束", VerticalAlignment = VerticalAlignment.Center
            });
            var field = fields[i] = new TextBox { PlaceholderText = "0" };
            AutomationProperties.SetName(field, labels[i] + (i < 2 ? "，已播放秒数" : "，剩余秒数"));
            Grid.SetColumn(field, 1);
            row.Children.Add(field);
            var capture = new Button { Content = "取当前" };
            AutomationProperties.SetName(capture, "用当前播放位置标记" + labels[i]);
            capture.Click += (_, _) =>
            {
                if (!stillCurrent()) return;
                try
                {
                    double position = getPosition();
                    if (!double.IsFinite(position) || position < 0 || position > duration)
                    {
                        status.Text = "暂时无法获取播放位置，请稍后再试。";
                        return;
                    }
                    double seconds = index < 2 ? position : duration - position;
                    field.Text = Math.Round(seconds, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture);
                }
                catch (Exception ex)
                {
                    ModLog.Error("Could not read smart skip position", ex);
                    status.Text = "暂时无法获取播放位置，请稍后再试。";
                }
            };
            Grid.SetColumn(capture, 2);
            row.Children.Add(capture);
            body.Children.Add(row);
        }

        body.Children.Add(new TextBlock
        {
            Text = $"留空按 0 秒计算，两项都为 0 时不跳过该段。片尾至少保留 {tail} 秒。\n点外部收起后可拖动进度条，本次播放保留草稿。点「取消」放弃草稿。",
            FontSize = 12, Opacity = 0.78, TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(status);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(clear);
        actions.Children.Add(cancel);
        actions.Children.Add(save);
        body.Children.Add(actions);

        // Switching the scope should never discard unsaved marks or silently edit the season.
        string[] ReadFields() => fields.Select(field => field.Text).ToArray();
        remember = () =>
        {
            if (discardDraft) return;
            draft.Fields[key] = ReadFields();
            draft.ScopeKey = key;
        };
        bool confirmingClear = false;
        Action? resetLearning = null;
        void ResetHint()
        {
            confirmingClear = false;
            resetLearning?.Invoke();
            bool season = key == seasonKey;
            clear.Content = season ? "清除本季" : series ? "清除本集" : "清除此片";
            clear.IsEnabled = (season ? seasonRule : itemRule) != null;
            status.Text = !series
                ? cfg.SmartSkip.MovieIntro ? "仅此片生效。电影仅提示跳过。" : "电影片头提示已关闭。保存后可在插件设置中开启。"
                : !hasSeason ? "缺少季集信息，仅按当前文件保存。"
                : season ? "单集标记优先。本季标记适用于没有单独设置的剧集。"
                : seasonRule != null ? "本集单独保存后优先，清除后沿用本季标记。" : "只对本集生效。";
        }
        void LoadScope()
        {
            if (!draft.Fields.TryGetValue(key, out var text))
            {
                var rule = key == itemKey ? itemRule ?? seasonRule : seasonRule;
                text = ["", "", "", ""];
                if (rule is { IntroEnd: > 0 })
                    (text[0], text[1]) = (rule.IntroStart.ToString(), rule.IntroEnd.ToString());
                if (rule is { OutroStartRemaining: > 0 })
                    (text[2], text[3]) = (rule.OutroStartRemaining.ToString(), rule.OutroEndRemaining.ToString());
            }
            for (int i = 0; i < fields.Length; i++) fields[i].Text = text[i];
            ResetHint();
        }
        void SwitchScope()
        {
            if (discardDraft || !stillCurrent() || scope.SelectedIndex < 0) return;
            string nextKey = scope.SelectedIndex == 1 ? seasonKey! : itemKey;
            if (key == nextKey) return;
            draft.Fields[key] = ReadFields();
            key = nextKey;
            LoadScope();
        }
        scope.SelectionChanged += (_, _) => SwitchScope();
        foreach (var field in fields) field.TextChanged += (_, _) => ResetHint();
        LoadScope();

        if (hasSeason && cfg.SmartSkip.LearnSeries)
        {
            string FillSeason(SkipRule proposed)
            {
                var latest = cfg.SmartSkip.GetRule(seasonKey!);
                if (seasonRule != latest || proposed != SkipLearning.Suggest(cfg.SmartSkip.GetSamples(seasonKey!), duration, latest))
                    return "本季记录已更新，请重新打开标记面板。";
                var merged = SkipLearning.Merge(seasonRule, proposed, duration);
                if (merged == null) return "建议与当前标记或片长不符，未填入。";
                scope.SelectedIndex = 1;
                SwitchScope();
                if (key != seasonKey) return "未切换到本季，建议未填入。";

                // Treat even a partially typed pair as a draft, including an explicit zero.
                bool Empty(int i) => fields[i].Text.Length == 0 && fields[i + 1].Text.Length == 0;
                bool intro = proposed.IntroEnd > 0 && seasonRule is not { IntroEnd: > 0 } && Empty(0);
                bool outro = proposed.OutroStartRemaining > 0 && seasonRule is not { OutroStartRemaining: > 0 } && Empty(2);
                if (!intro && !outro) return "本季已有标记或草稿，未覆盖。";
                if (intro)
                    (fields[0].Text, fields[1].Text) = (merged.IntroStart.ToString(), merged.IntroEnd.ToString());
                if (outro)
                    (fields[2].Text, fields[3].Text) = (merged.OutroStartRemaining.ToString(), merged.OutroEndRemaining.ToString());
                return "已填入本季草稿。";
            }
            var learning = CreateLearningPanel(seasonKey!, suggestion, stillCurrent, FillSeason, ResetHint, out resetLearning);
            body.Children.Insert(1, learning);
        }

        void Persist(SkipRule? rule)
        {
            if (!stillCurrent()) return;
            try
            {
                if (cfg.TrySaveSkipRule(key, rule))
                {
                    EndEdit();
                    return;
                }
            }
            catch (Exception ex) { ModLog.Error("Could not save smart skip rule", ex); }
            status.Text = "标记未保存，请检查插件目录的写入权限后重试。";
        }
        clear.Click += (_, _) =>
        {
            if (!stillCurrent()) return;
            if (confirmingClear) { Persist(null); return; }
            ResetHint();
            confirmingClear = true;
            clear.Content = "确认清除";
            status.Text = key == seasonKey ? "清除本季标记？已单独保存的各集标记将保留。" : "清除已保存的标记？";
        };
        save.Click += (_, _) =>
        {
            if (!stillCurrent()) return;
            ResetHint();
            int[] values = new int[4];
            for (int i = 0; i < fields.Length; i++)
            {
                var input = fields[i].Text.Trim();
                if (input.Length > 0 && !int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out values[i]))
                {
                    status.Text = $"{labels[i]}请填写非负整数秒。";
                    return;
                }
            }
            var rule = new SkipRule(values[0], values[1], values[2], values[3]);
            if (SmartSkipResolver.IsValidRule(rule, duration)) { Persist(rule); return; }
            status.Text = values.All(v => v == 0) ? "请至少标记一段，删除已有标记请用清除按钮。"
                : values[0] > 0 && values[0] >= values[1] ? "片头结束时间必须晚于开始时间。"
                : (values[2] > 0 || values[3] > 0) && values[2] <= Math.Max(tail, values[3]) ? $"片尾开始时的剩余秒数须大于结束值和 {tail} 秒。"
                : $"请检查两段是否重叠、超出时长或未留足最后 {tail} 秒。";
        };
        return new ScrollViewer
        {
            Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = Math.Clamp(anchor.XamlRoot.Size.Height - 90, 140, 640)
        };
    }

    private static FrameworkElement CreateLearningPanel(string seasonKey, SkipRule? suggestion, Func<bool> stillCurrent,
        Func<SkipRule, string> fillSeason, Action resetHint, out Action resetLearning)
    {
        var cfg = ModConfig.Current;
        var samples = cfg.SmartSkip.GetSamples(seasonKey);
        int Count(SkipPart part) => samples.Where(s => s.Part == part).Select(s => s.Episode).Distinct().Count();
        string summary = $"本季学习 · 片头 {Count(SkipPart.Intro)} 集，片尾 {Count(SkipPart.Outro)} 集";
        if (suggestion is { IntroEnd: > 0 })
            summary += $"\n片头建议 · 已播放 {suggestion.IntroStart} → {suggestion.IntroEnd} 秒";
        if (suggestion is { OutroStartRemaining: > 0 })
            summary += $"\n片尾建议 · 剩余 {suggestion.OutroStartRemaining} → {suggestion.OutroEndRemaining} 秒";
        if (suggestion != null) summary += "\n仅填空缺片段，核对并保存后生效。单集标记优先。";

        var panel = new StackPanel { Spacing = 4 };
        var info = new TextBlock { Text = summary, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(info);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        panel.Children.Add(buttons);
        var padding = new Thickness(6, 4, 6, 4);
        if (suggestion != null)
        {
            var fill = new Button { Content = "填入本季", Padding = padding };
            fill.Click += (_, _) =>
            {
                if (!stillCurrent() || !cfg.SmartSkip.LearnSeries) return;
                resetHint();
                info.Text = summary + "\n" + fillSeason(suggestion);
            };
            buttons.Children.Add(fill);
        }
        bool confirming = false;
        var clear = new Button { Padding = padding, IsEnabled = samples.Length > 0 };
        buttons.Children.Add(clear);
        resetLearning = () =>
        {
            confirming = false;
            clear.Content = "清除本季学习记录";
            info.Text = summary;
        };
        resetLearning();
        clear.Click += (_, _) =>
        {
            if (!stillCurrent() || !cfg.SmartSkip.LearnSeries) return;
            if (!confirming)
            {
                resetHint();
                confirming = true;
                clear.Content = "确认清除记录";
                info.Text = "清除本季学习记录？已保存的标记和草稿都会保留。";
                return;
            }
            resetHint();
            try
            {
                if (cfg.TryClearSkipHistory(seasonKey))
                {
                    buttons.Visibility = Visibility.Collapsed;
                    info.Text = summary = "本季学习记录已清除，已保存的标记和草稿已保留。";
                    return;
                }
            }
            catch (Exception ex) { ModLog.Error("Could not clear smart skip history", ex); }
            info.Text = "清除学习记录失败，请检查插件目录的写入权限后重试。";
        };
        return panel;
    }
}
