using CommonPluginsShared;
using CommonPluginsShared.Converters;
using CommonPluginsShared.Extensions;
using CommonPluginsShared.Models;
using HowLongToBeat.Models;
using HowLongToBeat.Models.Enumerations;
using HowLongToBeat.Services;
using Playnite.SDK;
using Playnite.SDK.Models;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace HowLongToBeat.Views
{
    public partial class HowLongToBeatView : UserControl
    {
        private HowLongToBeatDatabase PluginDatabase => HowLongToBeat.PluginDatabase;
        private GameHowLongToBeat GameHowLongToBeat { get; set; }
        private CancellationTokenSource _coverLoadCts;
        private HowLongToBeatViewData _viewDataContext;
        private string _coverPathInFlight = string.Empty;
        private string _coverPathApplied = string.Empty;


        public HowLongToBeatView(GameHowLongToBeat gameHowLongToBeat)
        {
            GameHowLongToBeat = gameHowLongToBeat;

            InitializeComponent();
            DataContext = new HowLongToBeatViewData();

            ApplyThemeResources();

            AttachViewModel();

            this.DataContextChanged += OnDataContextChanged;
            this.Unloaded += HowLongToBeatView_Unloaded;

            Init(gameHowLongToBeat);
        }

        private void SetCoverImageSource(string path)
        {
            string normalized = path ?? string.Empty;
            if (string.Equals(normalized, _coverPathInFlight, StringComparison.Ordinal)
                || string.Equals(normalized, _coverPathApplied, StringComparison.Ordinal))
            {
                Common.LogDebug($"SetCoverImageSource: skip duplicate path='{path}'");
                return;
            }

            try
            {
                Common.LogDebug($"SetCoverImageSource request for path='{path}'");

                _coverLoadCts?.Cancel();
                _coverLoadCts?.Dispose();
            }
            catch { }

            _coverPathInFlight = normalized;
            _coverPathApplied = string.Empty;
            _coverLoadCts = new CancellationTokenSource();
            CancellationToken token = _coverLoadCts.Token;
            _ = LoadCoverAsync(path, token);
        }

        private void MarkCoverLoadFinished(string path, bool applied)
        {
            string normalized = path ?? string.Empty;
            if (string.Equals(_coverPathInFlight, normalized, StringComparison.Ordinal))
            {
                _coverPathInFlight = string.Empty;
            }

            if (applied)
            {
                _coverPathApplied = normalized;
            }
        }

        private static readonly HttpClient _sharedHttpClient = new HttpClient();

        static HowLongToBeatView()
        {
            try
            {
                var ua = CommonPluginsShared.Web.UserAgent;
                if (!string.IsNullOrEmpty(ua))
                {
                    if (!_sharedHttpClient.DefaultRequestHeaders.UserAgent.TryParseAdd(ua))
                    {
                        try { _sharedHttpClient.DefaultRequestHeaders.Add("User-Agent", ua); } catch { }
                    }
                }
            }
            catch { }
        }

        private async Task LoadCoverAsync(string path, CancellationToken token)
        {
            try
            {
                Common.LogDebug($"LoadCoverAsync start path='{path}'");

                var img = null as Image;
                if (Dispatcher != null)
                {
                    await Dispatcher.InvokeAsync(() => { img = FindName("CoverImageControl") as Image; });
                }
                if (img == null || token.IsCancellationRequested)
                {
                    Common.LogDebug("LoadCoverAsync: image control missing or cancelled");
                    MarkCoverLoadFinished(path, false);
                    return;
                }

                if (Dispatcher != null)
                {
                    await Dispatcher.InvokeAsync(new Action(() =>
                    {
                        img.Opacity = 0;
                        var blurLocal = img.Effect as BlurEffect;
                        if (blurLocal == null)
                        {
                            img.Effect = new BlurEffect { Radius = 8 };
                        }
                        else
                        {
                            blurLocal.Radius = 8;
                        }
                    }));
                }

                if (string.IsNullOrEmpty(path) || token.IsCancellationRequested)
                {
                    Common.LogDebug("LoadCoverAsync: empty path or cancelled");
                    if (Dispatcher != null)
                    {
                        await Dispatcher.InvokeAsync(new Action(() => img.Source = null));
                    }

                    MarkCoverLoadFinished(path, string.IsNullOrEmpty(path) && !token.IsCancellationRequested);
                    return;
                }

                byte[] bytes = null;
                bool remoteHttp = Uri.IsWellFormedUriString(path, UriKind.Absolute)
                    && (path.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https:", StringComparison.OrdinalIgnoreCase));

                if (remoteHttp)
                {
                    if (HowLongToBeatApi.TryGetCachedCoverBytes(path, out bytes))
                    {
                        Common.LogDebug($"LoadCoverAsync: session cache hit len={bytes.Length} path='{path}'");
                    }
                    else
                    {
                        bytes = null;
                        bool firstGetContentTypeHtml = false;
                        Common.LogDebug($"LoadCoverAsync: downloading remote url '{path}'");
                        try
                        {
                            using (var resp = await _sharedHttpClient.GetAsync(path, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false))
                            {
                                if (!resp.IsSuccessStatusCode)
                                {
                                    Common.LogDebug($"LoadCoverAsync: HTTP {(int)resp.StatusCode} for '{path}'");
                                }
                                else
                                {
                                    string contentType = resp.Content.Headers.ContentType?.MediaType;
                                    bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                                    if (!string.IsNullOrEmpty(contentType)
                                        && contentType.IndexOf("html", StringComparison.OrdinalIgnoreCase) >= 0)
                                    {
                                        firstGetContentTypeHtml = true;
                                        Common.LogDebug($"LoadCoverAsync: Content-Type '{contentType}' treated as non-image");
                                    }
                                }
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            Common.LogDebug("LoadCoverAsync: cancelled during download");
                            MarkCoverLoadFinished(path, false);
                            return;
                        }
                        catch (Exception ex)
                        {
                            Common.LogError(ex, false, true, PluginDatabase.PluginName);
                            bytes = null;
                        }

                        bool firstGetHtmlChallenge = (firstGetContentTypeHtml && !HowLongToBeatApi.LooksLikeImageBytes(bytes))
                            || HowLongToBeatApi.LooksLikeHtmlOrChallengeBytes(bytes);

                        if (firstGetHtmlChallenge || !HowLongToBeatApi.LooksLikeImageBytes(bytes))
                        {
                            bytes = null;
                            try
                            {
                                HowLongToBeatApi api = PluginDatabase?.HowLongToBeatApi;
                                if (api != null && !token.IsCancellationRequested)
                                {
                                    if (firstGetHtmlChallenge)
                                    {
                                        try
                                        {
                                            LogManager.GetLogger().Warn($"LoadCoverAsync: HTML/challenge on first GET for '{path}'; skipping cookie retry → WebView");
                                        }
                                        catch { }

                                        byte[] wvBytes = await api.FetchCoverBytesViaWebViewAsync(path).ConfigureAwait(false);
                                        if (HowLongToBeatApi.LooksLikeImageBytes(wvBytes))
                                        {
                                            bytes = wvBytes;
                                            Common.LogDebug($"LoadCoverAsync: WebView cover ok len={bytes.Length}");
                                        }
                                        else
                                        {
                                            try { LogManager.GetLogger().Warn($"LoadCoverAsync: cover still unavailable after WebView for '{path}'"); } catch { }
                                        }
                                    }
                                    else
                                    {
                                        try
                                        {
                                            LogManager.GetLogger().Warn($"LoadCoverAsync: non-image payload for '{path}'; trying cookies then WebView");
                                        }
                                        catch { }

                                        byte[] cookieBytes = await api.TryDownloadCoverBytesWithCookiesAsync(path, token).ConfigureAwait(false);
                                        if (HowLongToBeatApi.LooksLikeImageBytes(cookieBytes))
                                        {
                                            bytes = cookieBytes;
                                            Common.LogDebug($"LoadCoverAsync: cookie retry ok len={bytes.Length}");
                                        }
                                        else
                                        {
                                            byte[] wvBytes = await api.FetchCoverBytesViaWebViewAsync(path).ConfigureAwait(false);
                                            if (HowLongToBeatApi.LooksLikeImageBytes(wvBytes))
                                            {
                                                bytes = wvBytes;
                                                Common.LogDebug($"LoadCoverAsync: WebView cover ok len={bytes.Length}");
                                            }
                                            else
                                            {
                                                try { LogManager.GetLogger().Warn($"LoadCoverAsync: cover still unavailable after WebView for '{path}'"); } catch { }
                                            }
                                        }
                                    }
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                Common.LogDebug("LoadCoverAsync: cancelled during cover fallback");
                                MarkCoverLoadFinished(path, false);
                                return;
                            }
                            catch (Exception ex)
                            {
                                Common.LogError(ex, false, true, PluginDatabase.PluginName);
                                bytes = null;
                            }
                        }

                        if (HowLongToBeatApi.LooksLikeImageBytes(bytes))
                        {
                            HowLongToBeatApi.CacheCoverBytes(path, bytes);
                        }
                    }
                }
                else if (File.Exists(path))
                {
                    Common.LogDebug($"LoadCoverAsync: loading local file '{path}'");
                    try
                    {
                        bytes = await Task.Run(() => File.ReadAllBytes(path), token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        Common.LogDebug("LoadCoverAsync: cancelled during file read");
                        MarkCoverLoadFinished(path, false);
                        return;
                    }
                    catch (Exception ex)
                    {
                        Common.LogError(ex, false, true, PluginDatabase.PluginName);
                        bytes = null;
                    }
                }
                else
                {
                    Common.LogDebug($"LoadCoverAsync: attempting read relative path '{path}'");
                    try
                    {
                        bytes = await Task.Run(() => File.ReadAllBytes(path), token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        Common.LogDebug("LoadCoverAsync: cancelled during relative file read");
                        MarkCoverLoadFinished(path, false);
                        return;
                    }
                    catch (Exception ex)
                    {
                        Common.LogError(ex, false, true, PluginDatabase.PluginName);
                        bytes = null;
                    }
                }

                if (token.IsCancellationRequested)
                {
                    Common.LogDebug("LoadCoverAsync: cancelled after load");
                    MarkCoverLoadFinished(path, false);
                    return;
                }

                if (bytes == null || bytes.Length == 0 || !HowLongToBeatApi.LooksLikeImageBytes(bytes))
                {
                    if (bytes != null && bytes.Length > 0 && HowLongToBeatApi.LooksLikeHtmlOrChallengeBytes(bytes))
                    {
                        try { LogManager.GetLogger().Warn($"LoadCoverAsync: skip WIC decode for challenge/HTML payload len={bytes.Length}"); } catch { }
                    }
                    else
                    {
                        Common.LogDebug("LoadCoverAsync: no image bytes loaded");
                    }

                    if (Dispatcher != null)
                    {
                        await Dispatcher.InvokeAsync(new Action(() => img.Source = null));
                    }

                    MarkCoverLoadFinished(path, false);
                    return;
                }

                BitmapImage bmp = null;
                try
                {
                    bmp = await Task.Run(() =>
                    {
                        try
                        {
                            using (var ms = new MemoryStream(bytes))
                            {
                                var b = new BitmapImage();
                                b.BeginInit();
                                b.CacheOption = BitmapCacheOption.OnLoad;
                                b.CreateOptions = BitmapCreateOptions.None;
                                b.StreamSource = ms;
                                b.EndInit();
                                b.Freeze();
                                return b;
                            }
                        }
                        catch (Exception ex)
                        {
                            // Unexpected decode failure after magic-byte guard — keep Error.
                            Common.LogError(ex, false, true, PluginDatabase.PluginName);
                            return null;
                        }
                    }, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Common.LogDebug("LoadCoverAsync: cancelled during bitmap creation");
                    MarkCoverLoadFinished(path, false);
                    return;
                }
                catch (Exception ex)
                {
                    Common.LogError(ex, false, true, PluginDatabase.PluginName);
                    bmp = null;
                }

                if (token.IsCancellationRequested)
                {
                    Common.LogDebug("LoadCoverAsync: cancelled after bitmap creation");
                    MarkCoverLoadFinished(path, false);
                    return;
                }

                if (bmp == null)
                {
                    Common.LogDebug("LoadCoverAsync: bmp is null after creation");
                    if (Dispatcher != null)
                    {
                        await Dispatcher.InvokeAsync(new Action(() => img.Source = null));
                    }

                    MarkCoverLoadFinished(path, false);
                    return;
                }

                if (Dispatcher != null)
                {
                    await Dispatcher.InvokeAsync(new Action(() =>
                    {
                        try
                        {
                            img.Source = bmp;

                            var opacityAnimation = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300));
                            img.BeginAnimation(UIElement.OpacityProperty, opacityAnimation);

                            if (img.Effect is BlurEffect blur2)
                            {
                                var blurAnimation = new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(400)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
                                blur2.BeginAnimation(BlurEffect.RadiusProperty, blurAnimation);
                            }

                            Common.LogDebug("LoadCoverAsync: image applied to control");
                            MarkCoverLoadFinished(path, true);
                        }
                        catch (Exception ex)
                        {
                            Common.LogError(ex, false, true, PluginDatabase.PluginName);
                            MarkCoverLoadFinished(path, false);
                        }
                    }));
                }
                else
                {
                    MarkCoverLoadFinished(path, false);
                }
            }
            catch (OperationCanceledException)
            {
                MarkCoverLoadFinished(path, false);
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
                MarkCoverLoadFinished(path, false);
            }
        }


        private void Init(GameHowLongToBeat gameHowLongToBeat)
        {
            Hltb_El1_Data.Text = string.Empty;
            Hltb_El1_DataUser.Text = string.Empty;
            Hltb_El1_DataUser_1.Text = string.Empty;
            Hltb_El1_DataUser_2.Text = string.Empty;
            Hltb_El1_DataUser_3.Text = string.Empty;

            Hltb_El2_Data.Text = string.Empty;
            Hltb_El2_DataUser.Text = string.Empty;
            Hltb_El2_DataUser_1.Text = string.Empty;
            Hltb_El2_DataUser_2.Text = string.Empty;
            Hltb_El2_DataUser_3.Text = string.Empty;

            Hltb_El3_Data.Text = string.Empty;
            Hltb_El3_DataUser.Text = string.Empty;
            Hltb_El3_DataUser_1.Text = string.Empty;
            Hltb_El3_DataUser_2.Text = string.Empty;
            Hltb_El3_DataUser_3.Text = string.Empty;

            HideUserEntryControls();

            HltbDataUser gameData = gameHowLongToBeat?.Items?.FirstOrDefault();

            if (gameData == null || gameData.Name.IsNullOrEmpty())
            {
                var emptyVm = DataContext as HowLongToBeatViewData;
                if (emptyVm != null)
                {
                    emptyVm.HasHltbId = false;
                    emptyVm.ClearUserEntry();
                }
                return;
            }

            if (gameData != null)
            {
                ((HowLongToBeatViewData)DataContext).HasHltbId = !gameData.Id.IsNullOrEmpty();

                ((HowLongToBeatViewData)DataContext).CoverImage = gameData.UrlImg;

                if (!PluginDatabase.PluginSettings.ShowHltbImg)
                {
                    if (!gameHowLongToBeat.CoverImage.IsNullOrEmpty())
                    {
                        ((HowLongToBeatViewData)DataContext).CoverImage = API.Instance.Database.GetFullFilePath(gameHowLongToBeat.CoverImage);
                    }
                }

                ((HowLongToBeatViewData)DataContext).GameContext = API.Instance.Database.Games.Get(gameHowLongToBeat.Id);
                ((HowLongToBeatViewData)DataContext).SourceLink = gameHowLongToBeat.SourceLink;

                try
                {
                    var hltb = gameHowLongToBeat.GetData()?.GameHltbData;
                    if (hltb != null)
                    {
                        ((HowLongToBeatViewData)DataContext).MainHours = hltb.MainStory;
                        ((HowLongToBeatViewData)DataContext).MainExtraHours = hltb.MainExtra;
                        ((HowLongToBeatViewData)DataContext).CompletionistHours = hltb.Completionist;

                        ((HowLongToBeatViewData)DataContext).MainHoursFormat = hltb.MainStoryFormat;
                        ((HowLongToBeatViewData)DataContext).MainExtraHoursFormat = hltb.MainExtraFormat;
                        ((HowLongToBeatViewData)DataContext).CompletionistHoursFormat = hltb.CompletionistFormat;
                    }
                }
                catch { }
            }

            if (!gameHowLongToBeat.HasData)
            {
                PART_GridProgressBar.Visibility = Visibility.Hidden;
                PART_TextBlock.Visibility = Visibility.Hidden;
            }

            if (gameData != null)
            {
                Hltb_El1.Visibility = Visibility.Hidden;
                Hltb_El1_Color.Visibility = Visibility.Hidden;
                Hltb_El2.Visibility = Visibility.Hidden;
                Hltb_El2_Color.Visibility = Visibility.Hidden;
                Hltb_El3.Visibility = Visibility.Hidden;
                Hltb_El3_Color.Visibility = Visibility.Hidden;


                List<TitleList> titleLists = PluginDatabase.GetUserHltbDataAll(gameHowLongToBeat.GetData().Id);
                TitleList titleList = null;
                if (titleLists != null && titleLists.Count > 0)
                {
                    for (int idx = 0; idx < titleLists.Count; idx++)
                    {
                        int ElIndicator = 0;
                        titleList = titleLists[idx];

                        RadioButton Hltb_0 = new RadioButton();
                        switch (idx)
                        {
                            case 0:
                                Hltb_0 = Hltb_El0;
                                break;
                            case 1:
                                Hltb_0 = Hltb_El0_1;
                                break;
                            case 2:
                                Hltb_0 = Hltb_El0_2;
                                break;
                            case 3:
                                Hltb_0 = Hltb_El0_3;
                                break;
                            default:
                                break;
                        }


                        if (!gameHowLongToBeat.UserGameId.IsNullOrEmpty() && gameHowLongToBeat.UserGameId.IsEqual(titleList.UserGameId))
                        {
                            Hltb_0.IsChecked = true;
                        }


                        LocalDateConverter localDateConverter = new LocalDateConverter();
                        string dateStart = localDateConverter.Convert(titleList.StartDate, null, null, CultureInfo.CurrentCulture).ToString();
                        string lastUpdate = localDateConverter.Convert(titleList.LastUpdate, null, null, CultureInfo.CurrentCulture).ToString();
                        string content = string.Empty;
                        if (!dateStart.IsNullOrEmpty())
                        {
                            content += ResourceProvider.GetString("LOCCommonStartDate") + ": " + dateStart;
                        }
                        if (!lastUpdate.IsNullOrEmpty())
                        {
                            if (!content.IsNullOrEmpty())
                            {
                                content += Environment.NewLine;
                            }
                            content += ResourceProvider.GetString("LOCCommonLastUpdate") + ": " + lastUpdate;
                        }
                        Hltb_0.Content = content;
                        Hltb_0.Tag = titleList.UserGameId;
                        Hltb_0.Visibility = Visibility.Visible;

                        if (idx == 0)
                        {
                            Hltb_El0_tb.Text = content;
                            Hltb_El0_tb.Tag = titleList.UserGameId;
                            Hltb_El0_tb.Visibility = Visibility.Visible;
                            Hltb_0.Visibility = Visibility.Collapsed;
                        }
                        else
                        {
                            Hltb_El0.Visibility = Visibility.Visible;
                            Hltb_El0_tb.Visibility = Visibility.Collapsed;
                        }

                        if (gameData.GameType != GameType.Multi)
                        {
                            ElIndicator += 1;
                            SetDataInView(ElIndicator, ResourceProvider.GetString("LOCHowLongToBeatMainStory"), gameData.GameHltbData.MainStoryFormat, (titleList != null) ? titleList.HltbUserData.MainStoryFormat : string.Empty, idx);
                            SetColor(ElIndicator, PluginDatabase.PluginSettings.ColorFirst.Color);

                            ElIndicator += 1;
                            SetDataInView(ElIndicator, ResourceProvider.GetString("LOCHowLongToBeatMainExtra"), gameData.GameHltbData.MainExtraFormat, (titleList != null) ? titleList.HltbUserData.MainExtraFormat : string.Empty, idx);
                            SetColor(ElIndicator, PluginDatabase.PluginSettings.ColorSecond.Color);

                            ElIndicator += 1;
                            SetDataInView(ElIndicator, ResourceProvider.GetString("LOCHowLongToBeatCompletionist"), gameData.GameHltbData.CompletionistFormat, (titleList != null) ? titleList.HltbUserData.CompletionistFormat : string.Empty, idx);
                            SetColor(ElIndicator, PluginDatabase.PluginSettings.ColorThird.Color);
                        }
                        else
                        {
                            ElIndicator += 1;
                            SetDataInView(ElIndicator, ResourceProvider.GetString("LOCHowLongToBeatSolo"), gameData.GameHltbData.SoloFormat, (titleList != null) ? titleList.HltbUserData.SoloFormat : string.Empty, idx);
                            SetColor(ElIndicator, PluginDatabase.PluginSettings.ColorFirstMulti.Color);

                            ElIndicator += 1;
                            SetDataInView(ElIndicator, ResourceProvider.GetString("LOCHowLongToBeatCoOp"), gameData.GameHltbData.CoOpFormat, (titleList != null) ? titleList.HltbUserData.CoOpFormat : string.Empty, idx);

                            ElIndicator += 1;
                            SetDataInView(ElIndicator, ResourceProvider.GetString("LOCHowLongToBeatVs"), gameData.GameHltbData.VsFormat, (titleList != null) ? titleList.HltbUserData.VsFormat : string.Empty, idx);
                        }
                    }
                }
                else if (gameData?.GameHltbData != null)
                {
                    Hltb_El0.Visibility = Visibility.Collapsed;
                    int ElIndicator = 0;

                    if (gameData.GameType != GameType.Multi)
                    {
                        ElIndicator += 1;
                        SetDataInView(ElIndicator, ResourceProvider.GetString("LOCHowLongToBeatMainStory"), gameData.GameHltbData.MainStoryFormat, (titleList != null) ? titleList.HltbUserData.MainStoryFormat : string.Empty, 0);
                        SetColor(ElIndicator, PluginDatabase.PluginSettings.ColorFirst.Color);

                        ElIndicator += 1;
                        SetDataInView(ElIndicator, ResourceProvider.GetString("LOCHowLongToBeatMainExtra"), gameData.GameHltbData.MainExtraFormat, (titleList != null) ? titleList.HltbUserData.MainExtraFormat : string.Empty, 0);
                        SetColor(ElIndicator, PluginDatabase.PluginSettings.ColorSecond.Color);

                        ElIndicator += 1;
                        SetDataInView(ElIndicator, ResourceProvider.GetString("LOCHowLongToBeatCompletionist"), gameData.GameHltbData.CompletionistFormat, (titleList != null) ? titleList.HltbUserData.CompletionistFormat : string.Empty, 0);
                        SetColor(ElIndicator, PluginDatabase.PluginSettings.ColorThird.Color);
                    }
                    else
                    {
                        ElIndicator += 1;
                        SetDataInView(ElIndicator, ResourceProvider.GetString("LOCHowLongToBeatSolo"), gameData.GameHltbData.SoloFormat, (titleList != null) ? titleList.HltbUserData.SoloFormat : string.Empty, 0);
                        SetColor(ElIndicator, PluginDatabase.PluginSettings.ColorFirstMulti.Color);

                        ElIndicator += 1;
                        SetDataInView(ElIndicator, ResourceProvider.GetString("LOCHowLongToBeatCoOp"), gameData.GameHltbData.CoOpFormat, (titleList != null) ? titleList.HltbUserData.CoOpFormat : string.Empty, 0);

                        ElIndicator += 1;
                        SetDataInView(ElIndicator, ResourceProvider.GetString("LOCHowLongToBeatVs"), gameData.GameHltbData.VsFormat, (titleList != null) ? titleList.HltbUserData.VsFormat : string.Empty, 0);
                    }
                }

                long rt = (gameHowLongToBeat.GetData()?.GameHltbData?.TimeToBeat ?? 0) - (long)gameHowLongToBeat.Game.Playtime;
                PlayTimeToStringConverterWithZero playTimeToStringConverterWithZero = new PlayTimeToStringConverterWithZero();
                TbRemainingTime.Text = rt > 0 ? (string)playTimeToStringConverterWithZero.Convert(rt, null, null, CultureInfo.CurrentCulture) : string.Empty;

                // Type data (HLTB) or VNDB reading speed (reuses DataType: Classic=Slow, Average=Normal, Median=Fast, Rushed=Total)
                if (!gameHowLongToBeat?.HasDataEmpty ?? false)
                {
                    var dataUser = gameHowLongToBeat.GetData();
                    var hltbData = dataUser?.GameHltbData;
                    if (hltbData == null)
                    {
                        Hltb_DataType.Text = string.Empty;
                    }
                    else if (dataUser.IsVndb)
                    {
                        var vndbSpeed = dataUser.VndbSpeedDataType ?? DataType.Average;
                        switch (vndbSpeed)
                        {
                            case DataType.Classic:
                                Hltb_DataType.Text = ResourceProvider.GetString("LOCHltbVndbSpeedSlow");
                                break;
                            case DataType.Average:
                                Hltb_DataType.Text = ResourceProvider.GetString("LOCHltbVndbSpeedNormal");
                                break;
                            case DataType.Median:
                                Hltb_DataType.Text = ResourceProvider.GetString("LOCHltbVndbSpeedFast");
                                break;
                            case DataType.Rushed:
                                Hltb_DataType.Text = ResourceProvider.GetString("LOCHltbVndbSpeedTotal");
                                break;
                            default:
                                Hltb_DataType.Text = ResourceProvider.GetString("LOCHltbVndbSpeedNormal");
                                break;
                        }
                    }
                    else
                    {
                        switch (hltbData.DataType)
                        {
                            case DataType.Classic:
                                Hltb_DataType.Text = ResourceProvider.GetString("LOCHltbSelectDataTypeClassic");
                                break;
                            case DataType.Average:
                                Hltb_DataType.Text = ResourceProvider.GetString("LOCHltbSelectDataTypeAverage");
                                break;
                            case DataType.Median:
                                Hltb_DataType.Text = ResourceProvider.GetString("LOCHltbSelectDataTypeMedian");
                                break;
                            case DataType.Rushed:
                                Hltb_DataType.Text = ResourceProvider.GetString("LOCHltbSelectDataTypeRushed");
                                break;
                            case DataType.Leisure:
                                Hltb_DataType.Text = ResourceProvider.GetString("LOCHltbSelectDataTypeLeisure");
                                break;
                            default:
                                Hltb_DataType.Text = ResourceProvider.GetString("LOCHltbSelectDataTypeLeisure");
                                break;
                        }
                    }
                }
            }
            else
            {
                Hltb_El0.Visibility = Visibility.Collapsed;
            }

            RefreshOptionalTagsViewModel(gameHowLongToBeat);
        }

        private void RefreshOptionalTagsViewModel(GameHowLongToBeat gameHowLongToBeat)
        {
            try
            {
                if (!(DataContext is HowLongToBeatViewData viewModel) || gameHowLongToBeat == null)
                {
                    return;
                }

                HltbDataUser gameData = gameHowLongToBeat.GetData();
                if (gameData == null || string.IsNullOrWhiteSpace(gameData.Id))
                {
                    viewModel.ClearUserEntry();
                    UpdateUserEntryUiVisibility(false);
                    return;
                }

                List<TitleList> titleLists = PluginDatabase.GetUserHltbDataAll(gameData.Id);
                if (titleLists == null || titleLists.Count == 0)
                {
                    viewModel.ClearUserEntry();
                    UpdateUserEntryUiVisibility(false);
                    return;
                }

                TitleList selected = PluginDatabase.GetUserHltbDataCurrent(gameData.Id, gameHowLongToBeat.UserGameId);
                viewModel.SetOptionalTagsFromTitleList(selected);
                UpdateUserEntryUiVisibility(viewModel.HasUserEntry);
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
            }
        }

        /// <summary>
        /// Hides all user-entry controls (dates, radios, user playtime columns).
        /// </summary>
        private void HideUserEntryControls()
        {
            Visibility collapsed = Visibility.Collapsed;

            Hltb_El0_tb.Visibility = collapsed;
            Hltb_El0.Visibility = collapsed;
            Hltb_El0_1.Visibility = collapsed;
            Hltb_El0_2.Visibility = collapsed;
            Hltb_El0_3.Visibility = collapsed;

            Hltb_El1_DataUser.Visibility = collapsed;
            Hltb_El1_DataUser_1.Visibility = collapsed;
            Hltb_El1_DataUser_2.Visibility = collapsed;
            Hltb_El1_DataUser_3.Visibility = collapsed;

            Hltb_El2_DataUser.Visibility = collapsed;
            Hltb_El2_DataUser_1.Visibility = collapsed;
            Hltb_El2_DataUser_2.Visibility = collapsed;
            Hltb_El2_DataUser_3.Visibility = collapsed;

            Hltb_El3_DataUser.Visibility = collapsed;
            Hltb_El3_DataUser_1.Visibility = collapsed;
            Hltb_El3_DataUser_2.Visibility = collapsed;
            Hltb_El3_DataUser_3.Visibility = collapsed;
        }

        /// <summary>
        /// Applies user-entry visibility after optional-tags state is refreshed.
        /// When a user entry exists, <see cref="Init"/> keeps per-control visibility.
        /// </summary>
        /// <param name="hasUserEntry">Whether the current game has an HLTB user profile entry.</param>
        private void UpdateUserEntryUiVisibility(bool hasUserEntry)
        {
            if (hasUserEntry)
            {
                return;
            }

            HideUserEntryControls();
        }


        private void SetColor(int elIndicator, Color color)
        {
            switch (elIndicator)
            {
                case 1:
                    Hltb_El1_Color.Background = new SolidColorBrush(color);
                    break;

                case 2:
                    Hltb_El2_Color.Background = new SolidColorBrush(color);
                    break;

                case 3:
                    Hltb_El3_Color.Background = new SolidColorBrush(color);
                    break;

                default:
                    break;
            }
        }

        private void SetDataInView(int elIndicator, string elText, string elData, string elDataUser, int idx)
        {
            TextBlock hltb_1 = new TextBlock();
            TextBlock hltb_2 = new TextBlock();
            TextBlock hltb_3 = new TextBlock();

            switch (idx)
            {
                case 0:
                    hltb_1 = Hltb_El1_DataUser;
                    hltb_2 = Hltb_El2_DataUser;
                    hltb_3 = Hltb_El3_DataUser;
                    break;

                case 1:
                    hltb_1 = Hltb_El1_DataUser_1;
                    hltb_2 = Hltb_El2_DataUser_1;
                    hltb_3 = Hltb_El3_DataUser_1;
                    break;

                case 2:
                    hltb_1 = Hltb_El1_DataUser_2;
                    hltb_2 = Hltb_El2_DataUser_2;
                    hltb_3 = Hltb_El3_DataUser_2;
                    break;

                case 3:
                    hltb_1 = Hltb_El1_DataUser_3;
                    hltb_2 = Hltb_El2_DataUser_3;
                    hltb_3 = Hltb_El3_DataUser_3;
                    break;

                default:
                    break;
            }


            switch (elIndicator)
            {
                case 1:
                    Hltb_El1.Text = elText;
                    Hltb_El1_Data.Text = elData;
                    hltb_1.Text = elDataUser;

                    hltb_1.Visibility = Visibility.Visible;
                    Hltb_El1.Visibility = Visibility.Visible;
                    Hltb_El1_Color.Visibility = Visibility.Visible;
                    break;

                case 2:
                    Hltb_El2.Text = elText;
                    Hltb_El2_Data.Text = elData;
                    hltb_2.Text = elDataUser;

                    hltb_2.Visibility = Visibility.Visible;
                    Hltb_El2.Visibility = Visibility.Visible;
                    Hltb_El2_Color.Visibility = Visibility.Visible;
                    break;

                case 3:
                    Hltb_El3.Text = elText;
                    Hltb_El3_Data.Text = elData;
                    hltb_3.Text = elDataUser;

                    hltb_3.Visibility = Visibility.Visible;
                    Hltb_El3.Visibility = Visibility.Visible;
                    Hltb_El3_Color.Visibility = Visibility.Visible;
                    break;

                default:
                    break;
            }
        }


        private void PART_SourceLink_Click(object sender, RoutedEventArgs e)
        {
            string url = (string)((Hyperlink)sender).Tag;
            if (!url.IsNullOrEmpty())
            {
                try
                {
                    var psi = new ProcessStartInfo(url) { UseShellExecute = true };
                    Process.Start(psi);
                }
                catch (Exception ex)
                {
                    Common.LogError(ex, false, true, PluginDatabase.PluginName);
                }
            }
        }

        private void CoverImage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            try
            {
                var fe = sender as FrameworkElement;
                string url = fe?.Tag as string;
                if (url.IsNullOrEmpty())
                {
                    if (DataContext is HowLongToBeatViewData ctx && ctx.SourceLink != null)
                    {
                        url = ctx.SourceLink.Url;
                    }
                }
                if (!url.IsNullOrEmpty())
                {
                    try
                    {
                        var psi = new ProcessStartInfo(url) { UseShellExecute = true };
                        Process.Start(psi);
                    }
                    catch (Exception ex)
                    {
                        Common.LogError(ex, false, true, PluginDatabase.PluginName);
                    }
                }
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
            }
        }


        private void ButtonDelete_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Guid id = (Guid)((FrameworkElement)sender).Tag;
                if (id != default)
                {
                    _ = HowLongToBeat.PluginDatabase.Remove(id);
                    ((Window)Parent).Close();
                }
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
            }
        }

        private void ButtonRefresh_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Guid id = (Guid)((FrameworkElement)sender).Tag;
                if (id != default)
                {
                    HowLongToBeat.PluginDatabase.Refresh(id);
                    GameHowLongToBeat gameHowLongToBeat = PluginDatabase.Get(id, true);
                    Init(gameHowLongToBeat);
                }
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
            }
        }


        private void TextBlock_MouseEnter(object sender, MouseEventArgs e)
        {
            TextBlock textBlock = (TextBlock)sender;

            Typeface typeface = new Typeface(
                textBlock.FontFamily,
                textBlock.FontStyle,
                textBlock.FontWeight,
                textBlock.FontStretch);

            FormattedText formattedText = new FormattedText(
                textBlock.Text,
                Thread.CurrentThread.CurrentCulture,
                textBlock.FlowDirection,
                typeface,
                textBlock.FontSize,
                textBlock.Foreground,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);

            ((ToolTip)((TextBlock)sender).ToolTip).Visibility = formattedText.Width > textBlock.DesiredSize.Width ? Visibility.Visible : Visibility.Hidden;
        }


        private void Hltb_El0_Checked(object sender, RoutedEventArgs e)
        {
            try
            {
                RadioButton rb = sender as RadioButton;
                if (rb.Tag != null)
                {
                    GameHowLongToBeat.UserGameId = rb.Tag.ToString();
                    PluginDatabase.Update(GameHowLongToBeat);
                    RefreshOptionalTagsViewModel(GameHowLongToBeat);
                }
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
            }
        }

        private void ViewData_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(HowLongToBeatViewData.CoverImage))
            {
                if (sender is HowLongToBeatViewData vm)
                {
                    if (Dispatcher != null)
                    {
                        _ = Dispatcher.BeginInvoke(new Action(() => SetCoverImageSource(vm.CoverImage)));
                    }
                }
            }
        }

        private void AttachViewModel()
        {
            try
            {
                // Detach previous
                if (_viewDataContext != null)
                {
                    _viewDataContext.PropertyChanged -= ViewData_PropertyChanged;

                    try
                    {
                        _coverLoadCts?.Cancel();
                        _coverLoadCts?.Dispose();
                    }
                    catch { }
                }

                _viewDataContext = DataContext as HowLongToBeatViewData;
                if (_viewDataContext != null)
                {
                    _viewDataContext.PropertyChanged += ViewData_PropertyChanged;
                }
            }
            catch { }
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            AttachViewModel();
        }

        private void HowLongToBeatView_Unloaded(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_viewDataContext != null)
                {
                    _viewDataContext.PropertyChanged -= ViewData_PropertyChanged;
                    _viewDataContext = null;
                }

                try
                {
                    _coverLoadCts?.Cancel();
                    _coverLoadCts?.Dispose();
                    _coverLoadCts = null;
                }
                catch { }

                _coverPathInFlight = string.Empty;
                _coverPathApplied = string.Empty;

                this.DataContextChanged -= OnDataContextChanged;
                this.Unloaded -= HowLongToBeatView_Unloaded;
            }
            catch { }
        }

        private void ApplyThemeResources()
        {
            try
            {
                var accent = ResourceProvider.GetResource("AccentColorBrush") as Brush ?? new SolidColorBrush(Colors.DarkCyan);
                var accentSecondary = ResourceProvider.GetResource("AccentSecondaryBrush") as Brush ?? new SolidColorBrush(Colors.RoyalBlue);
                var success = ResourceProvider.GetResource("SuccessBrush") as Brush ?? new SolidColorBrush(Colors.ForestGreen);

                this.Resources["DataColorClassicBrush"] = accent;
                this.Resources["DataColorAverageBrush"] = accentSecondary;
                this.Resources["DataColorCompletionistBrush"] = success;
            }
            catch { }
        }
    }


    public class HowLongToBeatViewData : ObservableObject
    {
        private static HowLongToBeatDatabase PluginDatabase => HowLongToBeat.PluginDatabase;
        private static ILogger Logger => LogManager.GetLogger();

        private static void LogVerbose(string message)
        {
            Common.LogDebug(message);
        }

        private bool _savedIsMarkAsReplay;
        private bool _savedIsIncludesDlc;

        public HowLongToBeatViewData()
        {
            SaveOptionalTagsCommand = new RelayCommand(SaveOptionalTags);
        }

        /// <summary>
        /// Saves optional tags to HowLongToBeat when the user clicks Save.
        /// </summary>
        public RelayCommand SaveOptionalTagsCommand { get; }

        private Game _gameContext;
        public Game GameContext { get => _gameContext; set => SetValue(ref _gameContext, value); }

        private SourceLink _sourceLink;
        public SourceLink SourceLink { get => _sourceLink; set => SetValue(ref _sourceLink, value); }

        private string _coverImage = string.Empty;
        public string CoverImage { get => _coverImage; set => SetValue(ref _coverImage, value); }

        private double _mainHours = 0;
        public double MainHours { get => _mainHours; set => SetValue(ref _mainHours, value); }

        private double _mainExtraHours = 0;
        public double MainExtraHours { get => _mainExtraHours; set => SetValue(ref _mainExtraHours, value); }

        private double _completionistHours = 0;
        public double CompletionistHours { get => _completionistHours; set => SetValue(ref _completionistHours, value); }

        private string _mainHoursFormat = string.Empty;
        public string MainHoursFormat { get => _mainHoursFormat; set => SetValue(ref _mainHoursFormat, value); }

        private string _mainExtraHoursFormat = string.Empty;
        public string MainExtraHoursFormat { get => _mainExtraHoursFormat; set => SetValue(ref _mainExtraHoursFormat, value); }

        private string _completionistHoursFormat = string.Empty;
        public string CompletionistHoursFormat { get => _completionistHoursFormat; set => SetValue(ref _completionistHoursFormat, value); }

        private bool _hasHltbId = false;
        public bool HasHltbId { get => _hasHltbId; set => SetValue(ref _hasHltbId, value); }

        private bool _hasUserEntry = false;
        public bool HasUserEntry { get => _hasUserEntry; set => SetValue(ref _hasUserEntry, value); }

        private string _selectedUserGameId = string.Empty;
        public string SelectedUserGameId { get => _selectedUserGameId; private set => SetValue(ref _selectedUserGameId, value); }

        private bool _isMarkAsReplay;
        public bool IsMarkAsReplay
        {
            get => _isMarkAsReplay;
            set
            {
                SetValue(ref _isMarkAsReplay, value);
                NotifySaveStateChanged();
            }
        }

        private bool _isIncludesDlc;
        public bool IsIncludesDlc
        {
            get => _isIncludesDlc;
            set
            {
                SetValue(ref _isIncludesDlc, value);
                NotifySaveStateChanged();
            }
        }

        private bool _isSavingOptionalTags;
        public bool IsSavingOptionalTags
        {
            get => _isSavingOptionalTags;
            private set
            {
                SetValue(ref _isSavingOptionalTags, value);
                NotifySaveStateChanged();
            }
        }

        /// <summary>
        /// True when optional tags differ from the last loaded or saved state and can be submitted.
        /// </summary>
        public bool CanSaveOptionalTags =>
            HasUserEntry
            && !IsSavingOptionalTags
            && !SelectedUserGameId.IsNullOrEmpty()
            && GameContext != null
            && (IsMarkAsReplay != _savedIsMarkAsReplay || IsIncludesDlc != _savedIsIncludesDlc);

        /// <summary>
        /// Loads optional tag values from a user profile entry.
        /// </summary>
        /// <param name="titleList">The selected HLTB user title entry.</param>
        public void SetOptionalTagsFromTitleList(TitleList titleList)
        {
            if (titleList == null || titleList.UserGameId.IsNullOrEmpty())
            {
                ClearUserEntry();
                return;
            }

            HasUserEntry = true;
            SelectedUserGameId = titleList.UserGameId;
            _savedIsMarkAsReplay = titleList.IsReplay;
            _savedIsIncludesDlc = titleList.IsIncludesDlc;
            ApplyTagValues(titleList.IsReplay, titleList.IsIncludesDlc);
            NotifySaveStateChanged();
        }

        /// <summary>
        /// Clears user-entry optional tag state (community-only view).
        /// </summary>
        public void ClearUserEntry()
        {
            HasUserEntry = false;
            SelectedUserGameId = string.Empty;
            _savedIsMarkAsReplay = false;
            _savedIsIncludesDlc = false;
            ApplyTagValues(false, false);
            NotifySaveStateChanged();
        }

        private void ApplyTagValues(bool isMarkAsReplay, bool isIncludesDlc)
        {
            _isMarkAsReplay = isMarkAsReplay;
            _isIncludesDlc = isIncludesDlc;
            OnPropertyChanged(nameof(IsMarkAsReplay));
            OnPropertyChanged(nameof(IsIncludesDlc));
        }

        private void SaveOptionalTags()
        {
            if (!CanSaveOptionalTags)
            {
                return;
            }

            _ = SaveOptionalTagsInternalAsync();
        }

        private async Task SaveOptionalTagsInternalAsync()
        {
            IsSavingOptionalTags = true;
            try
            {
                bool success = await PluginDatabase.UpdateOptionalTagsAsync(
                    GameContext,
                    SelectedUserGameId,
                    IsMarkAsReplay,
                    IsIncludesDlc).ConfigureAwait(true);

                if (success)
                {
                    _savedIsMarkAsReplay = IsMarkAsReplay;
                    _savedIsIncludesDlc = IsIncludesDlc;
                    NotifySaveStateChanged();
                    LogVerbose($"SaveOptionalTags: success for '{GameContext?.Name}' userGameId={SelectedUserGameId} replay={IsMarkAsReplay} includesDlc={IsIncludesDlc}");
                }
                else
                {
                    Logger.Warn($"SaveOptionalTags: failed for '{GameContext?.Name}' userGameId={SelectedUserGameId} replay={IsMarkAsReplay} includesDlc={IsIncludesDlc}");
                    if (GameContext != null)
                    {
                        API.Instance.Notifications.Add(new NotificationMessage(
                            $"{PluginDatabase.PluginName}-OptionalTagsSave-Error-{GameContext.Id}",
                            PluginDatabase.PluginName + Environment.NewLine + string.Format(
                                ResourceProvider.GetString("LOCHowLongToBeatErrorSubmitFailed"),
                                GameContext.Name),
                            NotificationType.Error));
                    }
                }
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
            }
            finally
            {
                IsSavingOptionalTags = false;
            }
        }

        private void NotifySaveStateChanged()
        {
            OnPropertyChanged(nameof(CanSaveOptionalTags));
        }
    }
}
