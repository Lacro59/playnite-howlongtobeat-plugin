using CommonPluginsControls.LiveChartsCommon;
using CommonPluginsShared.Converters;
using HowLongToBeat.Models;
using HowLongToBeat.Services;
using LiveCharts;
using LiveCharts.Wpf;
using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Playnite.SDK.Models;
using System.Threading.Tasks;
using System.Threading;
using CommonPluginsShared.Extensions;
using System.Collections.ObjectModel;
using CommonPluginsShared;
using System.Windows.Data;
using HowLongToBeat.Models.Enumerations;
using System.Windows.Media;
using CommonPluginsShared.Commands;

namespace HowLongToBeat.Views
{

    public partial class HowLongToBeatUserView : UserControl
    {
        private CancellationTokenSource _loadCts;
        private Task _loadTask;
        private CancellationTokenSource _playniteDataCts;
        private Task _playniteDataTask;
        private CancellationTokenSource _chartYearCts;
        private HashSet<Guid> _filteredGameIds;
        private HowLongToBeat Plugin { get; set; }
        private bool DisplayFirst { get; set; } = true;
        private bool _suppressPlaynitePlatformFilterEvents;
        private bool _suppressUserDataFilterEvents;

        private static HowLongToBeatDatabase PluginDatabase => HowLongToBeat.PluginDatabase;
        private UserViewDataContext UserViewDataContext { get; set; } = new UserViewDataContext();

        private class ChartComputationResult
        {
            public string[] Labels { get; set; }
            public List<CustomerForSingle> Items { get; set; }
        }

        private class UserDataStatsResult
        {
            public string CompletionsCount { get; set; }
            public string TimeSinglePlayer { get; set; }
            public string TimeCoOp { get; set; }
            public string TimeVs { get; set; }
            public string CountGameBeatenBeforeTime { get; set; }
            public string CountGameBeatenAfterTime { get; set; }
            public string AvgGameByMonth { get; set; }
            public string AvgTimeByGame { get; set; }
            public string CountGameBeatenReplays { get; set; }
            public string CountIncludesDlc { get; set; }
            public string CountGameRetired { get; set; }
            public string CountHltbListBacklog { get; set; }
            public string CountHltbListPlaying { get; set; }
            public string CountHltbListReplays { get; set; }
            public string CountHltbListCompleted { get; set; }
            public string CountHltbListRetired { get; set; }
            public string CountHltbListCustom { get; set; }
            public int PieBacklog { get; set; }
            public int PiePlaying { get; set; }
            public int PieReplaysList { get; set; }
            public int PieCompleted { get; set; }
            public int PieRetired { get; set; }
            public int PieCustom { get; set; }
            public int PieMarkedReplay { get; set; }
        }

        private class PlayniteDataLoadResult
        {
            public List<PlayniteData> Rows { get; set; }
            public List<string> Platforms { get; set; }
        }

        private bool PlayniteDataFilter(object item)
        {
            PlayniteData data = item as PlayniteData;
            if (data?.GameContext == null)
            {
                return false;
            }

            Game game = data.GameContext;

            if (PART_FilteredGames.IsChecked == true
                && _filteredGameIds != null
                && !_filteredGameIds.Contains(game.Id))
            {
                return false;
            }

            if (PART_HidePlayedGames.IsChecked == true && data.Playtime != 0)
            {
                return false;
            }

            if (PART_OnlyInstalledGames.IsChecked == true && !game.IsInstalled)
            {
                return false;
            }

            string platformFilter = PART_CbPlaynitePlatform?.SelectedItem?.ToString();
            if (!platformFilter.IsNullOrEmpty() && !platformFilter.IsEqual(FilterSettings.HltbListStatusAll))
            {
                if (game.Platforms == null
                    || !game.Platforms.Any(p => p != null && !p.Name.IsNullOrEmpty() && p.Name.IsEqual(platformFilter)))
                {
                    return false;
                }
            }

            return true;
        }

        private void ApplyThemeResources()
        {
            try
            {
                Brush accent = ResourceProvider.GetResource("AccentColorBrush") as Brush;
                if (accent == null)
                {
                    accent = ResourceProvider.GetResource("NormalBrush") as Brush ?? new SolidColorBrush(Colors.DarkCyan);
                }

                this.Resources["ChartAccentBrush"] = accent;

                Brush controlFg = ResourceProvider.GetResource("ControlForegroundBrush") as Brush;
                if (controlFg == null)
                {
                    controlFg = ResourceProvider.GetResource("NormalForeground") as Brush ?? Brushes.White;
                }

                this.Resources["PrimaryButtonForegroundBrush"] = controlFg ?? Brushes.White;
            }
            catch (Exception ex)
            {
                try { Common.LogError(ex, false, false, PluginDatabase.PluginName); } catch { }
            }
        }

        /// <summary>
        /// Enables persisted column visibility/order for the User Data list (JSON under plugin user data).
        /// </summary>
        private void ConfigureListViewGamesColumnPersistence()
        {
            if (ListViewGames == null || Plugin == null)
            {
                return;
            }

            try
            {
                ListViewGames.SaveColumnFilePath = Path.Combine(Plugin.GetPluginUserDataPath(), "ListViewColumns.json");
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, false, PluginDatabase.PluginName);
            }
        }

        public HowLongToBeatUserView(HowLongToBeat plugin)
        {
            Plugin = plugin;

            InitializeComponent();
            DataContext = UserViewDataContext;

            ConfigureListViewGamesColumnPersistence();

            ApplyThemeResources();

            this.Unloaded += (s, e) =>
            {
                DisposeCts();
            };

            if (!PluginDatabase.PluginSettings.EnableProgressBarInDataView)
            {
                GridView lvView = (GridView)ListViewDataGames.View;
                lvView.Columns.RemoveAt(lvView.Columns.Count - 1);
                lvView.Columns.RemoveAt(lvView.Columns.Count - 1);
            }

            if (PluginDatabase.UserHltbData?.TitlesList != null && PluginDatabase.UserHltbData.TitlesList.Count > 0)
            {
                SetFilter();

                PART_UserDataLoad.Visibility = Visibility.Visible;
                PART_Data.Visibility = Visibility.Collapsed;
                StartLoadUserData();
            }
            else
            {
                // Restore Playnite Data filters without waiting for LoadUserDataAsync / IsVisibleChanged
                // (those paths only run when TitlesList is non-empty).
                DisplayFirst = false;
                ApplyPlayniteDataFiltersFromSettings(PluginDatabase.PluginSettings?.filterSettings);
                SetPlayniteData();
                PART_UserData.Visibility = Visibility.Collapsed;
                PART_TabControl.SelectedIndex = 1;
            }
        }


        private void PART_BtRefreshUserData_Click(object sender, RoutedEventArgs e)
        {
            PART_Data.Visibility = Visibility.Hidden;

            PluginDatabase.RefreshUserData();

            SetFilter();

            StartLoadUserData();
        }

        private void StartLoadUserData()
        {
            try
            {
                DisposeLoadCts();
            }
            catch { }
            _loadCts = new CancellationTokenSource();
            _loadTask = LoadUserDataAsync(_loadCts.Token);
        }

        private async Task LoadUserDataAsync(CancellationToken cancellationToken)
        {
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                List<TitleList> titlesSnapshot = PluginDatabase.UserHltbData?.TitlesList != null
                    ? new List<TitleList>(PluginDatabase.UserHltbData.TitlesList)
                    : null;

                Task<ChartComputationResult> storeTask = ComputeChartDataStoreAsync(titlesSnapshot, cancellationToken);
                Task<ChartComputationResult> yearTask = ComputeChartDataYearAsync(titlesSnapshot, 4, cancellationToken);
                Task<ChartComputationResult> monthlyTask = ComputeChartDataAsync(titlesSnapshot, 16, cancellationToken);
                Task<UserDataStatsResult> statsTask = ComputeStatsAndHltbListsAsync(titlesSnapshot, cancellationToken);

                await Task.WhenAll(storeTask, yearTask, monthlyTask, statsTask).ConfigureAwait(false);

                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                ChartComputationResult storeResult = storeTask.Result;
                ChartComputationResult yearResult = yearTask.Result;
                ChartComputationResult monthlyResult = monthlyTask.Result;
                UserDataStatsResult statsResult = statsTask.Result;

                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher == null)
                {
                    return;
                }

                await dispatcher.InvokeAsync(() =>
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    try
                    {
                        ApplyColumnChartResult(
                            storeResult,
                            series => UserViewDataContext.ChartUserDataStore_Series = series,
                            labels => UserViewDataContext.ChartUserDataStoreLabelsX_Labels = labels);

                        ApplyColumnChartResult(
                            yearResult,
                            series => UserViewDataContext.ChartUserDataYear_Series = series,
                            labels => UserViewDataContext.ChartUserDataYearLabelsX_Labels = labels);

                        ApplyColumnChartResult(
                            monthlyResult,
                            series => UserViewDataContext.ChartUserData_Series = series,
                            labels => UserViewDataContext.ChartUserDataLabelsX_Labels = labels);

                        if (statsResult != null)
                        {
                            ApplyStatsAndHltbLists(statsResult);
                        }

                        PART_UserDataLoad.Visibility = Visibility.Collapsed;
                        PART_Data.Visibility = Visibility.Visible;

                        // Ensure the handler is not attached multiple times
                        try { PART_LvDataContener.IsVisibleChanged -= PART_PlayniteData_IsVisibleChanged; } catch { }
                        PART_LvDataContener.IsVisibleChanged += PART_PlayniteData_IsVisibleChanged;

                        if (DisplayFirst && PART_LvDataContener.IsVisible)
                        {
                            TriggerInitialPlayniteDataLoad();
                        }

                        sw.Stop();
                        Common.LogDebug(string.Format(
                            "[UserView][load-user-data] titles={0} ms={1}",
                            titlesSnapshot != null ? titlesSnapshot.Count : 0,
                            sw.ElapsedMilliseconds));
                    }
                    catch (Exception ex)
                    {
                        Common.LogError(ex, false, false, PluginDatabase.PluginName);
                    }
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Common.LogError(ex, false, false, PluginDatabase.PluginName);
            }
        }

        private static void ApplyColumnChartResult(
            ChartComputationResult result,
            Action<SeriesCollection> setSeries,
            Action<string[]> setLabels)
        {
            if (result == null)
            {
                return;
            }

            // LiveCharts WPF series must be created on STA/UI thread.
            ChartValues<CustomerForSingle> chartValues = new ChartValues<CustomerForSingle>();
            for (int i = 0; i < result.Items.Count; i++)
            {
                chartValues.Add(result.Items[i]);
            }

            SeriesCollection chartSeries = new SeriesCollection
            {
                new ColumnSeries
                {
                    Title = string.Empty,
                    Values = chartValues
                }
            };

            setSeries(chartSeries);
            setLabels(result.Labels);
        }

        private void ApplyStatsAndHltbLists(UserDataStatsResult statsResult)
        {
            string[] chartLabels = new string[]
            {
                ResourceProvider.GetString("LOCHltbUserListBacklog"),
                ResourceProvider.GetString("LOCHltbUserListPlaying"),
                ResourceProvider.GetString("LOCHltbUserListReplays"),
                ResourceProvider.GetString("LOCHltbUserListCompleted"),
                ResourceProvider.GetString("LOCHltbUserListRetired"),
                ResourceProvider.GetString("LOCHltbUserListCustom"),
                ResourceProvider.GetString("LOCHltbStatsMarkedAsReplayShort")
            };

            CustomerForSingle[] chartItems = new CustomerForSingle[]
            {
                new CustomerForSingle { Name = chartLabels[0], Values = statsResult.PieBacklog },
                new CustomerForSingle { Name = chartLabels[1], Values = statsResult.PiePlaying },
                new CustomerForSingle { Name = chartLabels[2], Values = statsResult.PieReplaysList },
                new CustomerForSingle { Name = chartLabels[3], Values = statsResult.PieCompleted },
                new CustomerForSingle { Name = chartLabels[4], Values = statsResult.PieRetired },
                new CustomerForSingle { Name = chartLabels[5], Values = statsResult.PieCustom },
                new CustomerForSingle { Name = chartLabels[6], Values = statsResult.PieMarkedReplay }
            };

            UserViewDataContext.ChartHltbLists_Series = BuildHltbListsPieSeries(chartItems);

            UserViewDataContext.CompletionsCount = statsResult.CompletionsCount;
            UserViewDataContext.TimeSinglePlayer = statsResult.TimeSinglePlayer;
            UserViewDataContext.TimeCoOp = statsResult.TimeCoOp;
            UserViewDataContext.TimeVs = statsResult.TimeVs;

            UserViewDataContext.CountGameBeatenBeforeTime = statsResult.CountGameBeatenBeforeTime;
            UserViewDataContext.CountGameBeatenAfterTime = statsResult.CountGameBeatenAfterTime;
            UserViewDataContext.AvgGameByMonth = statsResult.AvgGameByMonth;
            UserViewDataContext.AvgTimeByGame = statsResult.AvgTimeByGame;
            UserViewDataContext.CountGameBeatenReplays = statsResult.CountGameBeatenReplays;
            UserViewDataContext.CountIncludesDlc = statsResult.CountIncludesDlc;
            UserViewDataContext.CountGameRetired = statsResult.CountGameRetired;

            UserViewDataContext.CountHltbListBacklog = statsResult.CountHltbListBacklog;
            UserViewDataContext.CountHltbListPlaying = statsResult.CountHltbListPlaying;
            UserViewDataContext.CountHltbListReplays = statsResult.CountHltbListReplays;
            UserViewDataContext.CountHltbListCompleted = statsResult.CountHltbListCompleted;
            UserViewDataContext.CountHltbListRetiredList = statsResult.CountHltbListRetired;
            UserViewDataContext.CountHltbListCustom = statsResult.CountHltbListCustom;
        }

        private Task<ChartComputationResult> ComputeChartDataYearAsync(IReadOnlyList<TitleList> titles, int axis = 4, CancellationToken cancellationToken = default(CancellationToken))
        {
            return Task.Run(() =>
            {
                if (cancellationToken.IsCancellationRequested || titles == null)
                {
                    return null;
                }

                try
                {
                    string[] chartDataLabels = new string[axis];
                    List<CustomerForSingle> seriesItems = new List<CustomerForSingle>(axis);

                    for (int i = axis - 1; i >= 0; i--)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            return null;
                        }

                        string yearLabel = DateTime.Now.AddYears(-i).ToString("yyyy");
                        chartDataLabels[axis - 1 - i] = yearLabel;
                        seriesItems.Add(new CustomerForSingle
                        {
                            Name = yearLabel,
                            Values = 0
                        });
                    }

                    for (int t = 0; t < titles.Count; t++)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            return null;
                        }

                        TitleList titleList = titles[t];
                        if (titleList?.Completion != null)
                        {
                            string tempDateTime = ((DateTime)titleList.Completion).ToString("yyyy");
                            int index = Array.IndexOf(chartDataLabels, tempDateTime);
                            if (index >= 0)
                            {
                                seriesItems[index].Values += 1;
                            }
                        }
                    }

                    return new ChartComputationResult
                    {
                        Labels = chartDataLabels,
                        Items = seriesItems
                    };
                }
                catch (Exception ex)
                {
                    Common.LogError(ex, false, false, PluginDatabase.PluginName);
                    return null;
                }
            }, cancellationToken);
        }

        private async Task SetChartDataYearAsync(int axis = 4, CancellationToken cancellationToken = default(CancellationToken))
        {
            List<TitleList> titlesSnapshot = PluginDatabase.UserHltbData?.TitlesList != null
                ? new List<TitleList>(PluginDatabase.UserHltbData.TitlesList)
                : null;

            ChartComputationResult result = await ComputeChartDataYearAsync(titlesSnapshot, axis, cancellationToken).ConfigureAwait(false);
            if (result == null || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                return;
            }

            await dispatcher.InvokeAsync(() =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    ApplyColumnChartResult(
                        result,
                        series => UserViewDataContext.ChartUserDataYear_Series = series,
                        labels => UserViewDataContext.ChartUserDataYearLabelsX_Labels = labels);
                }
                catch (Exception ex)
                {
                    Common.LogError(ex, false, false, PluginDatabase.PluginName);
                }
            });
        }

        private Task<ChartComputationResult> ComputeChartDataStoreAsync(IReadOnlyList<TitleList> titles, CancellationToken cancellationToken = default(CancellationToken))
        {
            return Task.Run(() =>
            {
                if (cancellationToken.IsCancellationRequested || titles == null)
                {
                    return null;
                }

                try
                {
                    var dataLabel = titles
                        .Where(x => x.GameStatuses != null && x.GameStatuses.Any(y => y.Status == StatusType.Completed))
                        .GroupBy(x => x.Storefront)
                        .Select(x => new { Storefront = x.Key.IsNullOrEmpty() ? "Playnite" : x.Key, Count = x.Count() })
                        .OrderBy(x => x.Storefront)
                        .ToList();

                    string[] chartDataLabels = new string[dataLabel.Count];
                    List<CustomerForSingle> seriesItems = new List<CustomerForSingle>(dataLabel.Count);

                    for (int i = 0; i < dataLabel.Count; i++)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            return null;
                        }

                        chartDataLabels[i] = dataLabel[i].Storefront;
                        seriesItems.Add(new CustomerForSingle
                        {
                            Name = dataLabel[i].Storefront,
                            Values = dataLabel[i].Count
                        });
                    }

                    return new ChartComputationResult
                    {
                        Labels = chartDataLabels,
                        Items = seriesItems
                    };
                }
                catch (Exception ex)
                {
                    Common.LogError(ex, false, false, PluginDatabase.PluginName);
                    return null;
                }
            }, cancellationToken);
        }

        private Task<ChartComputationResult> ComputeChartDataAsync(IReadOnlyList<TitleList> titles, int axis = 16, CancellationToken cancellationToken = default(CancellationToken))
        {
            return Task.Run(() =>
            {
                if (cancellationToken.IsCancellationRequested || titles == null)
                {
                    return null;
                }

                try
                {
                    LocalDateYMConverter localDateYMConverter = new LocalDateYMConverter();

                    string[] chartDataLabels = new string[axis];
                    List<CustomerForSingle> seriesItems = new List<CustomerForSingle>(axis);

                    for (int i = axis - 1; i >= 0; i--)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            return null;
                        }

                        string monthLabel = (string)localDateYMConverter.Convert(DateTime.Now.AddMonths(-i), null, null, null);
                        chartDataLabels[axis - 1 - i] = monthLabel;
                        seriesItems.Add(new CustomerForSingle
                        {
                            Name = monthLabel,
                            Values = 0
                        });
                    }

                    for (int t = 0; t < titles.Count; t++)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            return null;
                        }

                        TitleList titleList = titles[t];
                        if (titleList?.Completion != null)
                        {
                            string tempDateTime = (string)localDateYMConverter.Convert((DateTime)titleList.Completion, null, null, null);
                            int index = Array.IndexOf(chartDataLabels, tempDateTime);
                            if (index >= 0)
                            {
                                seriesItems[index].Values += 1;
                            }
                        }
                    }

                    return new ChartComputationResult
                    {
                        Labels = chartDataLabels,
                        Items = seriesItems
                    };
                }
                catch (Exception ex)
                {
                    Common.LogError(ex, false, false, PluginDatabase.PluginName);
                    return null;
                }
            }, cancellationToken);
        }

        private static SeriesCollection BuildHltbListsPieSeries(IEnumerable<CustomerForSingle> items)
        {
            SeriesCollection series = new SeriesCollection();

            foreach (CustomerForSingle item in items)
            {
                if (item.Values <= 0)
                {
                    continue;
                }

                string sliceTitle = item.Name;
                series.Add(new PieSeries
                {
                    Title = sliceTitle,
                    Values = new ChartValues<double> { item.Values },
                    DataLabels = false,
                    LabelPoint = chartPoint => string.Format("{0}: {1}", sliceTitle, chartPoint.Y)
                });
            }

            return series;
        }

        private Task<UserDataStatsResult> ComputeStatsAndHltbListsAsync(IList<TitleList> titles, CancellationToken cancellationToken = default(CancellationToken))
        {
            return Task.Run(() =>
            {
                if (cancellationToken.IsCancellationRequested || titles == null)
                {
                    return null;
                }

                try
                {
                    PluginDatabase.LogUserDataTimeToBeatCoverage(titles);

                    HltbUserDataSummary summary = HowLongToBeatStats.GetUserDataSummary((IReadOnlyList<TitleList>)titles, cancellationToken);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return null;
                    }

                    PlayTimeToStringConverterWithZero converter = new PlayTimeToStringConverterWithZero();

                    return new UserDataStatsResult
                    {
                        CompletionsCount = summary.CompletionsCount.ToString(),
                        TimeSinglePlayer = (string)converter.Convert(summary.TimeSinglePlayer, null, null, CultureInfo.CurrentCulture),
                        TimeCoOp = (string)converter.Convert(summary.TimeCoOp, null, null, CultureInfo.CurrentCulture),
                        TimeVs = (string)converter.Convert(summary.TimeVs, null, null, CultureInfo.CurrentCulture),
                        CountGameBeatenBeforeTime = summary.CountGameBeatenBeforeTime.ToString(),
                        CountGameBeatenAfterTime = summary.CountGameBeatenAfterTime.ToString(),
                        AvgGameByMonth = string.Format("{0:0.0}", summary.AvgGameByMonth),
                        AvgTimeByGame = (string)converter.Convert(summary.AvgTimeByGame, null, null, CultureInfo.CurrentCulture),
                        CountGameBeatenReplays = summary.CountMarkedAsReplay.ToString(),
                        CountIncludesDlc = summary.CountIncludesDlc.ToString(),
                        CountGameRetired = summary.CountRetired.ToString(),
                        CountHltbListBacklog = summary.CountHltbListBacklog.ToString(),
                        CountHltbListPlaying = summary.CountHltbListPlaying.ToString(),
                        CountHltbListReplays = summary.CountHltbListReplays.ToString(),
                        CountHltbListCompleted = summary.CountHltbListCompleted.ToString(),
                        CountHltbListRetired = summary.CountHltbListRetired.ToString(),
                        CountHltbListCustom = summary.CountHltbListCustom.ToString(),
                        PieBacklog = summary.CountHltbListBacklog,
                        PiePlaying = summary.CountHltbListPlaying,
                        PieReplaysList = summary.CountHltbListReplays,
                        PieCompleted = summary.CountHltbListCompleted,
                        PieRetired = summary.CountHltbListRetired,
                        PieCustom = summary.CountHltbListCustom,
                        PieMarkedReplay = summary.CountMarkedAsReplay
                    };
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
                catch (Exception ex)
                {
                    Common.LogError(ex, false, false, PluginDatabase.PluginName);
                    return null;
                }
            }, cancellationToken);
        }

        private void CaptureFilteredGameIds()
        {
            if (PART_FilteredGames?.IsChecked == true && API.Instance.MainView?.FilteredGames != null)
            {
                _filteredGameIds = new HashSet<Guid>(
                    API.Instance.MainView.FilteredGames
                        .Where(g => g != null)
                        .Select(g => g.Id));
            }
            else
            {
                _filteredGameIds = null;
            }
        }

        private void ApplyPlayniteDataViewFilter()
        {
            if (ListViewDataGames?.ItemsSource == null)
            {
                return;
            }

            CaptureFilteredGameIds();

            CollectionView view = (CollectionView)CollectionViewSource.GetDefaultView(ListViewDataGames.ItemsSource);
            if (view != null)
            {
                using (view.DeferRefresh())
                {
                    view.Filter = PlayniteDataFilter;
                    ListViewDataGames.Sorting();
                }
            }
        }

        private void SetPlayniteData()
        {
            try
            {
                if (ListViewDataGames.ItemsSource != null)
                {
                    ApplyPlayniteDataViewFilter();
                    PART_DataLoad.Visibility = Visibility.Collapsed;
                    PART_LvDataContener.Visibility = Visibility.Visible;
                    return;
                }

                DisposePlayniteDataCts();
                _playniteDataCts = new CancellationTokenSource();
                _playniteDataTask = LoadPlayniteDataAsync(_playniteDataCts.Token);
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, false, PluginDatabase.PluginName);
                PART_DataLoad.Visibility = Visibility.Collapsed;
                PART_LvDataContener.Visibility = Visibility.Visible;
            }
        }

        private async Task LoadPlayniteDataAsync(CancellationToken cancellationToken)
        {
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            PART_DataLoad.Visibility = Visibility.Visible;
            PART_LvDataContener.Visibility = Visibility.Collapsed;

            bool enableProgressBar = PluginDatabase.PluginSettings.EnableProgressBarInDataView;
            PluginDatabase.PluginSettings.filterSettings.EnsureNestedFilters();
            string savedPlatform = PluginDatabase.PluginSettings.filterSettings.PlayniteData.Platform;
            CaptureFilteredGameIds();

            try
            {
                PlayniteDataLoadResult result = await Task.Run(() =>
                {
                    List<PlayniteData> rows = new List<PlayniteData>();
                    HashSet<string> platformSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (GameHowLongToBeat cached in PluginDatabase.GetAllCache())
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            return null;
                        }

                        if (cached == null || cached.HasDataEmpty || cached.Hidden)
                        {
                            continue;
                        }

                        Game game = API.Instance.Database.Games.Get(cached.Id);
                        if (game == null)
                        {
                            continue;
                        }

                        long timeToBeat = cached.GetData()?.GameHltbData?.TimeToBeat ?? 0;
                        string source = PlayniteTools.GetSourceName(game);
                        rows.Add(new PlayniteData(game, timeToBeat, source, enableProgressBar));

                        if (game.Platforms != null)
                        {
                            for (int i = 0; i < game.Platforms.Count; i++)
                            {
                                Platform platform = game.Platforms[i];
                                if (platform != null && !platform.Name.IsNullOrEmpty())
                                {
                                    platformSet.Add(platform.Name);
                                }
                            }
                        }
                    }

                    platformSet.Add(FilterSettings.HltbListStatusAll);
                    List<string> platforms = platformSet.OrderBy(x => x).ToList();

                    return new PlayniteDataLoadResult
                    {
                        Rows = rows,
                        Platforms = platforms
                    };
                }, cancellationToken).ConfigureAwait(false);

                if (result == null || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher == null)
                {
                    return;
                }

                await dispatcher.InvokeAsync(() =>
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    try
                    {
                        string currentPlatform = PART_CbPlaynitePlatform?.SelectedItem?.ToString();
                        if (currentPlatform.IsNullOrEmpty())
                        {
                            currentPlatform = PluginDatabase.PluginSettings?.filterSettings?.PlayniteData?.Platform ?? savedPlatform;
                        }

                        SetPlaynitePlatformFilterItems(result.Platforms, currentPlatform);
                        CaptureFilteredGameIds();

                        ListViewDataGames.ItemsSource = result.Rows;

                        CollectionView view = (CollectionView)CollectionViewSource.GetDefaultView(ListViewDataGames.ItemsSource);
                        if (view != null)
                        {
                            using (view.DeferRefresh())
                            {
                                view.Filter = PlayniteDataFilter;
                                ListViewDataGames.Sorting();
                            }
                        }

                        sw.Stop();
                        Common.LogDebug(string.Format(
                            "[UserView][load-playnite-data] rows={0} platforms={1} ms={2}",
                            result.Rows.Count,
                            result.Platforms.Count,
                            sw.ElapsedMilliseconds));
                    }
                    catch (Exception ex)
                    {
                        Common.LogError(ex, false, false, PluginDatabase.PluginName);
                    }
                    finally
                    {
                        PART_DataLoad.Visibility = Visibility.Collapsed;
                        PART_LvDataContener.Visibility = Visibility.Visible;
                    }
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Common.LogError(ex, false, false, PluginDatabase.PluginName);
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null)
                {
                    await dispatcher.InvokeAsync(() =>
                    {
                        if (!cancellationToken.IsCancellationRequested)
                        {
                            PART_DataLoad.Visibility = Visibility.Collapsed;
                            PART_LvDataContener.Visibility = Visibility.Visible;
                        }
                    });
                }
            }
        }

        private void TriggerInitialPlayniteDataLoad()
        {
            DisplayFirst = false;
            ApplyPlayniteDataFiltersFromSettings(PluginDatabase.PluginSettings?.filterSettings);
            SetPlayniteData();
        }

        private void PART_PlayniteData_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (((FrameworkElement)sender).Visibility == Visibility.Visible && DisplayFirst)
            {
                TriggerInitialPlayniteDataLoad();
            }
        }


        #region Filter

        private void InitializeHltbListStatusCombo()
        {
            if (PART_CbHltbListStatus.Items.Count > 0)
            {
                return;
            }

            PART_CbHltbListStatus.Items.Add(CreateHltbListStatusFilterItem(FilterSettings.HltbListStatusAll, "LOCHltbFilterHltbListStatusAll"));
            PART_CbHltbListStatus.Items.Add(CreateHltbListStatusFilterItem(StatusType.Backlog.ToString(), "LOCHltbUserListBacklog"));
            PART_CbHltbListStatus.Items.Add(CreateHltbListStatusFilterItem(StatusType.Playing.ToString(), "LOCHltbUserListPlaying"));
            PART_CbHltbListStatus.Items.Add(CreateHltbListStatusFilterItem(StatusType.Replays.ToString(), "LOCHltbUserListReplays", "LOCHltbUserListReplaysTooltip"));
            PART_CbHltbListStatus.Items.Add(CreateHltbListStatusFilterItem(StatusType.Completed.ToString(), "LOCHltbUserListCompleted"));
            PART_CbHltbListStatus.Items.Add(CreateHltbListStatusFilterItem(StatusType.Retired.ToString(), "LOCHltbUserListRetired"));
            PART_CbHltbListStatus.Items.Add(CreateHltbListStatusFilterItem(StatusType.CustomTab.ToString(), "LOCHltbUserListCustom"));
        }

        private static ComboBoxItem CreateHltbListStatusFilterItem(string tag, string localizationKey, string tooltipLocalizationKey = null)
        {
            ComboBoxItem item = new ComboBoxItem
            {
                Content = ResourceProvider.GetString(localizationKey),
                Tag = tag
            };

            if (!tooltipLocalizationKey.IsNullOrEmpty())
            {
                item.ToolTip = ResourceProvider.GetString(tooltipLocalizationKey);
            }

            return item;
        }

        private void SelectHltbListStatusFilter(string savedToken)
        {
            string token = savedToken.IsNullOrEmpty() ? FilterSettings.HltbListStatusAll : savedToken;
            foreach (ComboBoxItem item in PART_CbHltbListStatus.Items)
            {
                if (item.Tag != null && item.Tag.ToString().IsEqual(token))
                {
                    PART_CbHltbListStatus.SelectedItem = item;
                    return;
                }
            }

            PART_CbHltbListStatus.SelectedIndex = 0;
        }

        private string GetSelectedHltbListStatusFilter()
        {
            if (PART_CbHltbListStatus.SelectedItem is ComboBoxItem item && item.Tag != null)
            {
                return item.Tag.ToString();
            }

            return FilterSettings.HltbListStatusAll;
        }

        private static bool MatchesHltbListStatusFilter(TitleList title, string listStatusFilter)
        {
            if (listStatusFilter.IsNullOrEmpty() || listStatusFilter.IsEqual(FilterSettings.HltbListStatusAll))
            {
                return true;
            }

            StatusType statusType;
            if (!Enum.TryParse(listStatusFilter, out statusType))
            {
                return true;
            }

            return title.HasHltbListStatus(statusType);
        }

        private void SetFilter()
        {
            if (PluginDatabase.UserHltbData?.TitlesList == null)
            {
                return;
            }

            _suppressUserDataFilterEvents = true;
            try
            {
                InitializeHltbListStatusCombo();

                List<TitleList> titles = PluginDatabase.UserHltbData.TitlesList;

                // Filter
                List<string> listYear = titles.Select(x => x.Completion?.ToString("yyyy") ?? "----").Distinct().OrderBy(x => x).ToList();
                PART_CbYear.ItemsSource = null;
                PART_CbYear.ItemsSource = listYear;
                PART_CbYear.SelectedIndex = 0;

                List<string> listStoreFront = titles.Where(x => !x.Storefront.IsNullOrEmpty()).Select(y => y.Storefront).Distinct().ToList();
                listStoreFront.AddMissing("----");
                listStoreFront = listStoreFront.OrderBy(x => x).ToList();
                PART_CbStorefront.ItemsSource = null;
                PART_CbStorefront.ItemsSource = listStoreFront;
                PART_CbStorefront.SelectedIndex = 0;

                List<string> listPlatform = titles.Where(x => !x.Platform.IsNullOrEmpty()).Select(y => y.Platform).Distinct().ToList();
                listPlatform.AddMissing("----");
                listPlatform = listPlatform.OrderBy(x => x).ToList();
                PART_CbPlatform.ItemsSource = null;
                PART_CbPlatform.ItemsSource = listPlatform;
                PART_CbPlatform.SelectedIndex = 0;
            }
            finally
            {
                _suppressUserDataFilterEvents = false;
            }

            ApplyFilterSettingsToUi(PluginDatabase.PluginSettings.filterSettings);
        }

        private void ApplyFilterSettingsToUi(FilterSettings filterSettings)
        {
            if (filterSettings == null)
            {
                FilterData(
                    PART_NameSearch?.Text,
                    PART_CbYear?.SelectedItem?.ToString(),
                    PART_CbStorefront?.SelectedItem?.ToString(),
                    PART_CbPlatform?.SelectedItem?.ToString());
                return;
            }

            filterSettings.EnsureNestedFilters();
            UserDataFilterSettings userData = filterSettings.UserData;

            _suppressUserDataFilterEvents = true;
            try
            {
                SelectComboBoxValue(PART_CbYear, userData.Year);
                SelectComboBoxValue(PART_CbStorefront, userData.Storefront);
                SelectComboBoxValue(PART_CbPlatform, userData.Platform);

                PART_NameSearch.Text = userData.NameSearch ?? string.Empty;
                PART_Replays.IsChecked = userData.OnlyReplays;
                PART_IncludesDlc.IsChecked = userData.OnlyIncludesDlc;
                PART_OnlyNotPlayed.IsChecked = userData.OnlyNotPlayed;
                PART_OnlyInstalled.IsChecked = userData.OnlyInstalled;
                SelectHltbListStatusFilter(userData.HltbListStatus);
            }
            finally
            {
                _suppressUserDataFilterEvents = false;
            }

            ConfigureTitleListSort(filterSettings);
            FilterData(
                PART_NameSearch.Text,
                PART_CbYear.SelectedItem?.ToString(),
                PART_CbStorefront.SelectedItem?.ToString(),
                PART_CbPlatform.SelectedItem?.ToString(),
                applySort: false);
            ListViewGames?.ApplyConfiguredSort();

            ApplyPlayniteDataFiltersFromSettings(filterSettings);
        }

        private static void SelectComboBoxValue(ComboBox comboBox, string value)
        {
            if (comboBox?.ItemsSource == null)
            {
                return;
            }

            int index = 0;
            foreach (object item in comboBox.ItemsSource)
            {
                if (item != null && item.ToString().IsEqual(value))
                {
                    comboBox.SelectedIndex = index;
                    return;
                }

                index++;
            }

            comboBox.SelectedIndex = 0;
        }

        private void ApplyPlayniteDataFiltersFromSettings(FilterSettings filterSettings)
        {
            if (filterSettings == null || PART_FilteredGames == null || PART_HidePlayedGames == null || PART_OnlyInstalledGames == null)
            {
                return;
            }

            filterSettings.EnsureNestedFilters();
            PlayniteDataFilterSettings playniteData = filterSettings.PlayniteData;

            PART_FilteredGames.IsChecked = playniteData.UsedFilteredGames;
            PART_HidePlayedGames.IsChecked = playniteData.OnlyNotPlayed;
            PART_OnlyInstalledGames.IsChecked = playniteData.OnlyInstalled;

            if (ListViewDataGames?.ItemsSource != null)
            {
                RefreshPlaynitePlatformFilterCombo(playniteData.Platform);
                ApplyPlayniteDataViewFilter();
            }
            else if (PART_CbPlaynitePlatform != null)
            {
                RefreshPlaynitePlatformFilterCombo(playniteData.Platform);
            }
        }

        private void SetPlaynitePlatformFilterItems(List<string> platforms, string selectedPlatform)
        {
            if (PART_CbPlaynitePlatform == null)
            {
                return;
            }

            _suppressPlaynitePlatformFilterEvents = true;
            try
            {
                PART_CbPlaynitePlatform.ItemsSource = null;
                PART_CbPlaynitePlatform.ItemsSource = platforms;
                SelectComboBoxValue(
                    PART_CbPlaynitePlatform,
                    selectedPlatform.IsNullOrEmpty() ? FilterSettings.HltbListStatusAll : selectedPlatform);
            }
            finally
            {
                _suppressPlaynitePlatformFilterEvents = false;
            }
        }

        private void RefreshPlaynitePlatformFilterCombo(string selectedPlatform)
        {
            if (PART_CbPlaynitePlatform == null)
            {
                return;
            }

            HashSet<string> listPlatform = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (ListViewDataGames?.ItemsSource != null)
            {
                foreach (PlayniteData row in ListViewDataGames.ItemsSource.OfType<PlayniteData>())
                {
                    if (row?.GameContext?.Platforms == null)
                    {
                        continue;
                    }

                    foreach (Platform platform in row.GameContext.Platforms)
                    {
                        if (platform != null && !platform.Name.IsNullOrEmpty())
                        {
                            listPlatform.Add(platform.Name);
                        }
                    }
                }
            }

            listPlatform.Add(FilterSettings.HltbListStatusAll);
            SetPlaynitePlatformFilterItems(listPlatform.OrderBy(x => x).ToList(), selectedPlatform);
        }

        private static string GetSortingDataName(TitleListSort titleListSort)
        {
            switch (titleListSort)
            {
                case TitleListSort.GameName:
                    return "GameName";
                case TitleListSort.Platform:
                    return "Platform";
                case TitleListSort.Completion:
                    return "Completion";
                case TitleListSort.LastUpdate:
                    return "LastUpdate";
                case TitleListSort.CurrentTime:
                    return "CurrentTime";
                default:
                    return "Completion";
            }
        }

        private static TitleListSort GetTitleListSortFromSortingDataName(string sortingDataName)
        {
            if (sortingDataName.IsEqual("GameName"))
            {
                return TitleListSort.GameName;
            }

            if (sortingDataName.IsEqual("Platform"))
            {
                return TitleListSort.Platform;
            }

            if (sortingDataName.IsEqual("Completion"))
            {
                return TitleListSort.Completion;
            }

            if (sortingDataName.IsEqual("LastUpdate"))
            {
                return TitleListSort.LastUpdate;
            }

            if (sortingDataName.IsEqual("CurrentTime"))
            {
                return TitleListSort.CurrentTime;
            }

            return TitleListSort.Completion;
        }

        private void ApplyTitleListSortFromFilterSettings()
        {
            ApplyTitleListSort(PluginDatabase.PluginSettings.filterSettings);
        }

        private void ConfigureTitleListSort(FilterSettings filterSettings)
        {
            if (filterSettings == null || ListViewGames == null)
            {
                return;
            }

            filterSettings.EnsureNestedFilters();
            UserDataFilterSettings userData = filterSettings.UserData;

            ListViewGames.SortingSortDirection = userData.IsAsc ? ListSortDirection.Ascending : ListSortDirection.Descending;
            ListViewGames.SortingDefaultDataName = GetSortingDataName(userData.TitleListSort);
        }

        private void ApplyTitleListSort(FilterSettings filterSettings)
        {
            if (filterSettings == null || ListViewGames == null)
            {
                return;
            }

            ConfigureTitleListSort(filterSettings);
            ListViewGames.ApplyConfiguredSort();
        }

        private void GetCurrentTitleListSort(out TitleListSort sort, out bool isAsc)
        {
            ICollectionView view = ListViewGames.ItemsSource != null
                ? CollectionViewSource.GetDefaultView(ListViewGames.ItemsSource)
                : null;

            if (view != null && view.SortDescriptions.Count > 0)
            {
                SortDescription sortDescription = view.SortDescriptions[0];
                sort = GetTitleListSortFromSortingDataName(sortDescription.PropertyName);
                isAsc = sortDescription.Direction == ListSortDirection.Ascending;
                return;
            }

            sort = GetTitleListSortFromSortingDataName(ListViewGames.SortingDefaultDataName);
            isAsc = ListViewGames.SortingSortDirection == ListSortDirection.Ascending;
        }


        private void TextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_suppressUserDataFilterEvents)
            {
                return;
            }

            try
            {
                FilterData(PART_NameSearch.Text, PART_CbYear.Text, PART_CbStorefront.Text, PART_CbPlatform.Text);
            }
            catch { }
        }

        private void PART_CbYear_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressUserDataFilterEvents)
            {
                return;
            }

            try
            {
                if (((ComboBox)sender).SelectedValue != null)
                {
                    string year = ((ComboBox)sender).SelectedValue.ToString();
                    FilterData(PART_NameSearch.Text, year, PART_CbStorefront.Text, PART_CbPlatform.Text);
                }
            }
            catch { }
        }

        private void PART_CbStorefront_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressUserDataFilterEvents)
            {
                return;
            }

            try
            {
                if (((ComboBox)sender).SelectedValue != null)
                {
                    string storeFront = ((ComboBox)sender).SelectedValue.ToString();
                    FilterData(PART_NameSearch.Text, PART_CbYear.Text, storeFront, PART_CbPlatform.Text);
                }
            }
            catch { }
        }

        private void PART_CbPlatform_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressUserDataFilterEvents)
            {
                return;
            }

            try
            {
                if (((ComboBox)sender).SelectedValue != null)
                {
                    string platform = ((ComboBox)sender).SelectedValue.ToString();
                    FilterData(PART_NameSearch.Text, PART_CbYear.Text, PART_CbStorefront.Text, platform);
                }
            }
            catch { }
        }

        private void PART_CbHltbListStatus_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressUserDataFilterEvents)
            {
                return;
            }

            try
            {
                if (PART_CbHltbListStatus.SelectedItem != null)
                {
                    FilterData(PART_NameSearch.Text, PART_CbYear.Text, PART_CbStorefront.Text, PART_CbPlatform.Text);
                }
            }
            catch { }
        }

        private void CheckBox_Checked(object sender, RoutedEventArgs e)
        {
            if (_suppressUserDataFilterEvents)
            {
                return;
            }

            try
            {
                FilterData(PART_NameSearch.Text, PART_CbYear.Text, PART_CbStorefront.Text, PART_CbPlatform.Text);
            }
            catch { }
        }


        private void FilterData(string name, string year, string storeFront, string platform, bool applySort = true)
        {
            if (PluginDatabase.UserHltbData?.TitlesList == null)
            {
                UserViewDataContext.ItemsSource = new ObservableCollection<TitleList>();
                return;
            }

            IEnumerable<TitleList> filtered = PluginDatabase.UserHltbData.TitlesList;

            if (!year.IsNullOrEmpty() && !year.IsEqual("----"))
            {
                filtered = filtered.Where(x => x.Completion != null && ((DateTime)x.Completion).ToString("yyyy").IsEqual(year));
            }

            if (!storeFront.IsNullOrEmpty() && !storeFront.IsEqual("----"))
            {
                filtered = filtered.Where(x => x.Storefront != null && x.Storefront.IsEqual(storeFront));
            }

            if (!platform.IsNullOrEmpty() && !platform.IsEqual("----"))
            {
                filtered = filtered.Where(x => x.Platform != null && x.Platform.IsEqual(platform));
            }

            if (!name.IsNullOrEmpty())
            {
                filtered = filtered.Where(x => x.GameName != null && x.GameName.Contains(name, StringComparison.InvariantCultureIgnoreCase));
            }

            if (PART_Replays.IsChecked == true)
            {
                filtered = filtered.Where(x => x.IsReplay);
            }

            if (PART_IncludesDlc.IsChecked == true)
            {
                filtered = filtered.Where(x => x.IsIncludesDlc);
            }

            if (PART_OnlyNotPlayed.IsChecked == true)
            {
                filtered = filtered.Where(x => x.CurrentTime == 0);
            }

            if (PART_OnlyInstalled.IsChecked == true)
            {
                filtered = filtered.Where(IsTitleLinkedAndInstalled);
            }

            string hltbListStatus = GetSelectedHltbListStatusFilter();
            if (!hltbListStatus.IsEqual(FilterSettings.HltbListStatusAll))
            {
                filtered = filtered.Where(x => MatchesHltbListStatusFilter(x, hltbListStatus));
            }

            UserViewDataContext.ItemsSource = filtered.ToObservable();

            if (applySort)
            {
                ListViewGames.Sorting();
            }
        }

        /// <summary>
        /// Returns true when the HLTB title is linked to an installed Playnite game.
        /// Titles without a resolved Playnite link are excluded.
        /// </summary>
        private static bool IsTitleLinkedAndInstalled(TitleList title)
        {
            if (title == null || !title.GameExist)
            {
                return false;
            }

            Game game = API.Instance.Database.Games.Get(title.GameId);
            return game != null && game.IsInstalled;
        }

        #endregion


        private void StartChartDataYear(int axis)
        {
            DisposeChartYearCts();
            _chartYearCts = new CancellationTokenSource();
            _ = SetChartDataYearAsync(axis, _chartYearCts.Token);
        }

        private void PART_ExpandChartYear_Click(object sender, RoutedEventArgs e)
        {
            Button bt = sender as Button;
            switch (bt.Tag.ToString())
            {
                case "0":
                    StartChartDataYear(12);
                    PART_ChartUserData.Visibility = Visibility.Collapsed;
                    Grid.SetColumnSpan(PART_ChartUserDataYear, 3);
                    Grid.SetColumnSpan(PART_ExpandChartYear, 3);
                    bt.Content = "\ue9b0";
                    bt.Tag = "1";
                    break;

                case "1":
                    StartChartDataYear(4);
                    PART_ChartUserData.Visibility = Visibility.Visible;
                    Grid.SetColumnSpan(PART_ChartUserDataYear, 1);
                    Grid.SetColumnSpan(PART_ExpandChartYear, 1);
                    bt.Content = "\ue9a8";
                    bt.Tag = "0";
                    break;

                default:
                    break;
            }
        }



        private void PART_FilteredGames_Click(object sender, RoutedEventArgs e)
        {
            SetPlayniteData();
        }

        private void PART_HidePlayedGames_Click(object sender, RoutedEventArgs e)
        {
            SetPlayniteData();
        }

        private void PART_OnlyInstalledGames_Click(object sender, RoutedEventArgs e)
        {
            SetPlayniteData();
        }

        private void PART_CbPlaynitePlatform_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressPlaynitePlatformFilterEvents || ListViewDataGames?.ItemsSource == null)
            {
                return;
            }

            SetPlayniteData();
        }


        private void ClearFilter1_Click(object sender, RoutedEventArgs e)
        {
            FilterSettings filterSettings = PluginDatabase.PluginSettings.filterSettings;
            filterSettings.ResetToDefaults();
            ApplyFilterSettingsToUi(filterSettings);
        }
        private void SavedFilter1_Click(object sender, RoutedEventArgs e)
        {
            SaveFilterSettings();
        }

        private void SaveFilterSettings()
        {
            FilterSettings filterSettings = PluginDatabase.PluginSettings.filterSettings;
            filterSettings.EnsureNestedFilters();

            UserDataFilterSettings userData = filterSettings.UserData;
            userData.NameSearch = PART_NameSearch.Text ?? string.Empty;
            userData.Year = PART_CbYear.SelectedItem?.ToString() ?? "----";
            userData.Storefront = PART_CbStorefront.SelectedItem?.ToString() ?? "----";
            userData.Platform = PART_CbPlatform.SelectedItem?.ToString() ?? "----";
            userData.HltbListStatus = GetSelectedHltbListStatusFilter();
            userData.OnlyReplays = PART_Replays.IsChecked == true;
            userData.OnlyIncludesDlc = PART_IncludesDlc.IsChecked == true;
            userData.OnlyNotPlayed = PART_OnlyNotPlayed.IsChecked == true;
            userData.OnlyInstalled = PART_OnlyInstalled.IsChecked == true;

            TitleListSort sort;
            bool isAsc;
            GetCurrentTitleListSort(out sort, out isAsc);
            userData.TitleListSort = sort;
            userData.IsAsc = isAsc;

            PlayniteDataFilterSettings playniteData = filterSettings.PlayniteData;
            playniteData.UsedFilteredGames = PART_FilteredGames.IsChecked == true;
            playniteData.OnlyNotPlayed = PART_HidePlayedGames.IsChecked == true;
            playniteData.OnlyInstalled = PART_OnlyInstalledGames.IsChecked == true;
            playniteData.Platform = PART_CbPlaynitePlatform.SelectedItem?.ToString() ?? FilterSettings.HltbListStatusAll;

            filterSettings.LegacySortMigrated = true;
            filterSettings.NestedFiltersMigrated = true;

            Plugin.SavePluginSettings(PluginDatabase.PluginSettings);
        }


        private void PART_TabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (Part_Found != null)
            {
                Part_Found.Visibility = PART_TabControl.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private void DisposeLoadCts()
        {
            try { _loadCts?.Cancel(); } catch { }
            try { _loadCts?.Dispose(); } catch { }
            _loadCts = null;
            _loadTask = null;
        }

        private void DisposePlayniteDataCts()
        {
            try { _playniteDataCts?.Cancel(); } catch { }
            try { _playniteDataCts?.Dispose(); } catch { }
            _playniteDataCts = null;
            _playniteDataTask = null;
        }

        private void DisposeChartYearCts()
        {
            try { _chartYearCts?.Cancel(); } catch { }
            try { _chartYearCts?.Dispose(); } catch { }
            _chartYearCts = null;
        }

        private void DisposeCts()
        {
            DisposeLoadCts();
            DisposePlayniteDataCts();
            DisposeChartYearCts();
        }
    }


    public class PlayniteData : ObservableObject
    {
        private static readonly PlayTimeToStringConverterWithZero TimeConverter = new PlayTimeToStringConverterWithZero();

        private readonly bool _isPrecomputed;
        private readonly string _source;
        private readonly long _timeToBeat;
        private readonly long _remainingTime;
        private readonly string _remainingTimeFormat;
        private readonly bool _gameExist;

        /// <summary>
        /// Initializes an empty instance for compatibility with existing callers and designers.
        /// </summary>
        public PlayniteData()
        {
        }

        /// <summary>
        /// Initializes an instance with precomputed database fields to avoid repeated lookups during UI binding.
        /// </summary>
        public PlayniteData(Game gameContext, long timeToBeat, string source, bool viewProgressBar)
        {
            GameContext = gameContext;
            ViewProgressBar = viewProgressBar;
            _source = source ?? string.Empty;
            _timeToBeat = timeToBeat;
            ulong playtime = gameContext != null ? gameContext.Playtime : 0;
            _remainingTime = timeToBeat - (long)playtime > 0 ? timeToBeat - (long)playtime : 0;
            _remainingTimeFormat = _remainingTime > 0
                ? (string)TimeConverter.Convert(_remainingTime, null, null, CultureInfo.CurrentCulture)
                : string.Empty;
            _gameExist = gameContext != null;
            _isPrecomputed = true;
        }

        public Game GameContext { get; set; }
        public bool ViewProgressBar { get; set; }

        public string GameName => GameContext?.Name ?? string.Empty;
        public string Icon => GameContext?.Icon;
        public Guid GameId => GameContext != null ? GameContext.Id : Guid.Empty;
        public string Source => _isPrecomputed ? _source : PlayniteTools.GetSourceName(GameContext);
        public string CompletionStatus => GameContext?.CompletionStatus?.Name ?? string.Empty;
        public ulong Playtime => GameContext != null ? GameContext.Playtime : 0;
        public long TimeToBeat => _isPrecomputed ? _timeToBeat : (HowLongToBeat.PluginDatabase.Get(GameId, true)?.GetData()?.GameHltbData?.TimeToBeat ?? 0);
        public long RemainingTime
        {
            get
            {
                if (_isPrecomputed)
                {
                    return _remainingTime;
                }

                long timeToBeat = TimeToBeat;
                long diff = timeToBeat - (long)Playtime;
                return diff > 0 ? diff : 0;
            }
        }

        public string RemainingTimeFormat
        {
            get
            {
                if (_isPrecomputed)
                {
                    return _remainingTimeFormat;
                }

                long remaining = RemainingTime;
                return remaining > 0
                    ? (string)TimeConverter.Convert(remaining, null, null, CultureInfo.CurrentCulture)
                    : string.Empty;
            }
        }

        public RelayCommand<Guid> GoToGame => CommandsNavigation.GoToGame;

        public bool GameExist => _isPrecomputed ? _gameExist : API.Instance.Database.Games.Get(GameId) != null;
    }


    public class UserViewDataContext : ObservableObject
    {
        private ObservableCollection<TitleList> itemsSource = new ObservableCollection<TitleList>();
        public ObservableCollection<TitleList> ItemsSource { get => itemsSource; set => SetValue(ref itemsSource, value); }


        private SeriesCollection chartUserDataStore_Series = new SeriesCollection();
        public SeriesCollection ChartUserDataStore_Series { get => chartUserDataStore_Series; set => SetValue(ref chartUserDataStore_Series, value); }

        private string[] chartUserDataStoreLabelsX_Labels = new string[0];
        public string[] ChartUserDataStoreLabelsX_Labels { get => chartUserDataStoreLabelsX_Labels; set => SetValue(ref chartUserDataStoreLabelsX_Labels, value); }


        private SeriesCollection chartUserDataYear_Series = new SeriesCollection();
        public SeriesCollection ChartUserDataYear_Series { get => chartUserDataYear_Series; set => SetValue(ref chartUserDataYear_Series, value); }

        private string[] chartUserDataYearLabelsX_Labels = new string[0];
        public string[] ChartUserDataYearLabelsX_Labels { get => chartUserDataYearLabelsX_Labels; set => SetValue(ref chartUserDataYearLabelsX_Labels, value); }


        private SeriesCollection chartUserData_Series = new SeriesCollection();
        public SeriesCollection ChartUserData_Series { get => chartUserData_Series; set => SetValue(ref chartUserData_Series, value); }

        private string[] chartUserDataLabelsX_Labels = new string[0];
        public string[] ChartUserDataLabelsX_Labels { get => chartUserDataLabelsX_Labels; set => SetValue(ref chartUserDataLabelsX_Labels, value); }


        private SeriesCollection chartHltbLists_Series = new SeriesCollection();
        public SeriesCollection ChartHltbLists_Series { get => chartHltbLists_Series; set => SetValue(ref chartHltbLists_Series, value); }

        private string[] chartHltbListsLabelsX_Labels = new string[0];
        public string[] ChartHltbListsLabelsX_Labels { get => chartHltbListsLabelsX_Labels; set => SetValue(ref chartHltbListsLabelsX_Labels, value); }


        private string completionsCount = "--";
        public string CompletionsCount { get => completionsCount; set => SetValue(ref completionsCount, value); }


        private string timeSinglePlayer = "--";
        public string TimeSinglePlayer { get => timeSinglePlayer; set => SetValue(ref timeSinglePlayer, value); }

        private string timeCoOp = "--";
        public string TimeCoOp { get => timeCoOp; set => SetValue(ref timeCoOp, value); }

        private string timeVs = "--";
        public string TimeVs { get => timeVs; set => SetValue(ref timeVs, value); }


        private string countGameBeatenBeforeTime = "--";
        public string CountGameBeatenBeforeTime { get => countGameBeatenBeforeTime; set => SetValue(ref countGameBeatenBeforeTime, value); }

        private string countGameBeatenAfterTime = "--";
        public string CountGameBeatenAfterTime { get => countGameBeatenAfterTime; set => SetValue(ref countGameBeatenAfterTime, value); }

        private string avgGameByMonth = "--";
        public string AvgGameByMonth { get => avgGameByMonth; set => SetValue(ref avgGameByMonth, value); }

        private string avgTimeByGame = "--";
        public string AvgTimeByGame { get => avgTimeByGame; set => SetValue(ref avgTimeByGame, value); }

        private string countGameBeatenReplays = "--";
        public string CountGameBeatenReplays { get => countGameBeatenReplays; set => SetValue(ref countGameBeatenReplays, value); }

        private string countIncludesDlc = "--";
        public string CountIncludesDlc { get => countIncludesDlc; set => SetValue(ref countIncludesDlc, value); }

        private string countGameRetired = "--";
        public string CountGameRetired { get => countGameRetired; set => SetValue(ref countGameRetired, value); }

        private string countHltbListBacklog = "--";
        public string CountHltbListBacklog { get => countHltbListBacklog; set => SetValue(ref countHltbListBacklog, value); }

        private string countHltbListPlaying = "--";
        public string CountHltbListPlaying { get => countHltbListPlaying; set => SetValue(ref countHltbListPlaying, value); }

        private string countHltbListReplays = "--";
        public string CountHltbListReplays { get => countHltbListReplays; set => SetValue(ref countHltbListReplays, value); }

        private string countHltbListCompleted = "--";
        public string CountHltbListCompleted { get => countHltbListCompleted; set => SetValue(ref countHltbListCompleted, value); }

        private string countHltbListRetiredList = "--";
        public string CountHltbListRetiredList { get => countHltbListRetiredList; set => SetValue(ref countHltbListRetiredList, value); }

        private string countHltbListCustom = "--";
        public string CountHltbListCustom { get => countHltbListCustom; set => SetValue(ref countHltbListCustom, value); }
    }
}
