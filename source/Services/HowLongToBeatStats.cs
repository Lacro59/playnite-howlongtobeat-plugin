using HowLongToBeat.Models;
using HowLongToBeat.Models.Enumerations;
using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HowLongToBeat.Services
{
    /// <summary>
    /// Precomputed statistics and list counts for the User Data tab.
    /// </summary>
    public class HltbUserDataSummary
    {
        /// <summary>Total number of titles marked as completed.</summary>
        public int CompletionsCount { get; set; }

        /// <summary>Sum of single-player completion times in seconds.</summary>
        public long TimeSinglePlayer { get; set; }

        /// <summary>Sum of co-op times in seconds.</summary>
        public long TimeCoOp { get; set; }

        /// <summary>Sum of versus times in seconds.</summary>
        public long TimeVs { get; set; }

        /// <summary>Number of completed games beaten faster than community time.</summary>
        public int CountGameBeatenBeforeTime { get; set; }

        /// <summary>Number of completed games beaten at or above community time.</summary>
        public int CountGameBeatenAfterTime { get; set; }

        /// <summary>Average number of completed titles per active month.</summary>
        public double AvgGameByMonth { get; set; }

        /// <summary>Average submitted time per completed title in seconds.</summary>
        public long AvgTimeByGame { get; set; }

        /// <summary>Number of titles flagged as replay.</summary>
        public int CountMarkedAsReplay { get; set; }

        /// <summary>Number of titles flagged as including DLC.</summary>
        public int CountIncludesDlc { get; set; }

        /// <summary>Number of titles retired.</summary>
        public int CountRetired { get; set; }

        /// <summary>Number of titles in the Backlog list.</summary>
        public int CountHltbListBacklog { get; set; }

        /// <summary>Number of titles in the Playing list.</summary>
        public int CountHltbListPlaying { get; set; }

        /// <summary>Number of titles in the Replays list.</summary>
        public int CountHltbListReplays { get; set; }

        /// <summary>Number of titles in the Completed list.</summary>
        public int CountHltbListCompleted { get; set; }

        /// <summary>Number of titles in the Retired list.</summary>
        public int CountHltbListRetired { get; set; }

        /// <summary>Number of titles in a custom list.</summary>
        public int CountHltbListCustom { get; set; }
    }

    public class HowLongToBeatStats
    {
        private static ILogger Logger => LogManager.GetLogger();
        private static HowLongToBeatDatabase PluginDatabase => HowLongToBeat.PluginDatabase;

        /// <summary>
        /// Computes all User Data summary metrics and HLTB profile list counts in a single pass.
        /// </summary>
        /// <param name="titles">User titles snapshot to aggregate.</param>
        /// <param name="cancellationToken">Token used to abort aggregation cleanly.</param>
        /// <returns>Aggregated summary metrics for the provided titles.</returns>
        /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is canceled.</exception>
        public static HltbUserDataSummary GetUserDataSummary(IReadOnlyList<TitleList> titles, CancellationToken cancellationToken = default(CancellationToken))
        {
            HltbUserDataSummary summary = new HltbUserDataSummary();
            if (titles == null || titles.Count == 0)
            {
                return summary;
            }

            Dictionary<string, int> dataByMonth = new Dictionary<string, int>();
            long avgTimeTotal = 0;
            double avgTimeCount = 0;

            for (int i = 0; i < titles.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                TitleList titleList = titles[i];
                if (titleList == null)
                {
                    continue;
                }

                if (titleList.GameStatuses != null && titleList.GameStatuses.Any(y => y.Status == StatusType.Completed))
                {
                    summary.CompletionsCount++;
                }

                if (titleList.HltbUserData != null)
                {
                    if (titleList.HltbUserData.Completionist != 0)
                    {
                        summary.TimeSinglePlayer += titleList.HltbUserData.Completionist;
                    }
                    else if (titleList.HltbUserData.MainExtra != 0)
                    {
                        summary.TimeSinglePlayer += titleList.HltbUserData.MainExtra;
                    }
                    else if (titleList.HltbUserData.MainStory != 0)
                    {
                        summary.TimeSinglePlayer += titleList.HltbUserData.MainStory;
                    }

                    summary.TimeCoOp += titleList.HltbUserData.CoOp;
                    summary.TimeVs += titleList.HltbUserData.Vs;

                    long userTimeToBeat = titleList.HltbUserData.TimeToBeat;
                    if (titleList.Completion != null && userTimeToBeat != 0)
                    {
                        avgTimeCount++;
                        avgTimeTotal += userTimeToBeat;

                        long communityTimeToBeat = PluginDatabase.Get(titleList.GameId, true)?.GetData()?.GameHltbData?.TimeToBeat ?? 0;
                        if (communityTimeToBeat > 0)
                        {
                            if (communityTimeToBeat > userTimeToBeat)
                            {
                                summary.CountGameBeatenBeforeTime++;
                            }
                            else
                            {
                                summary.CountGameBeatenAfterTime++;
                            }
                        }
                    }
                }

                string month = titleList.Completion?.ToString("yyyy-MM");
                if (!month.IsNullOrEmpty())
                {
                    if (dataByMonth.TryGetValue(month, out int monthCount))
                    {
                        dataByMonth[month] = monthCount + 1;
                    }
                    else
                    {
                        dataByMonth.Add(month, 1);
                    }
                }

                if (titleList.IsReplay)
                {
                    summary.CountMarkedAsReplay++;
                }

                if (titleList.IsIncludesDlc)
                {
                    summary.CountIncludesDlc++;
                }

                if (titleList.IsRetired)
                {
                    summary.CountRetired++;
                }

                if (titleList.HasHltbListStatus(StatusType.Backlog))
                {
                    summary.CountHltbListBacklog++;
                }

                if (titleList.HasHltbListStatus(StatusType.Playing))
                {
                    summary.CountHltbListPlaying++;
                }

                if (titleList.HasHltbListStatus(StatusType.Replays))
                {
                    summary.CountHltbListReplays++;
                }

                if (titleList.HasHltbListStatus(StatusType.Completed))
                {
                    summary.CountHltbListCompleted++;
                }

                if (titleList.HasHltbListStatus(StatusType.Retired))
                {
                    summary.CountHltbListRetired++;
                }

                if (titleList.HasHltbListStatus(StatusType.CustomTab))
                {
                    summary.CountHltbListCustom++;
                }
            }

            if (dataByMonth.Count > 0)
            {
                double monthTotal = 0;
                foreach (KeyValuePair<string, int> data in dataByMonth)
                {
                    monthTotal += data.Value;
                }

                summary.AvgGameByMonth = monthTotal / dataByMonth.Count;
            }

            if (avgTimeCount > 0)
            {
                summary.AvgTimeByGame = (long)(avgTimeTotal / avgTimeCount);
            }

            return summary;
        }


        public static double GetAvgGameByMonth()
        {
            double result = 0;

            Dictionary<string, int> DataByMonth = new Dictionary<string, int>();
            foreach (TitleList titleList in PluginDatabase.UserHltbData.TitlesList)
            {
                string Month = titleList.Completion?.ToString("yyyy-MM");
                if (!Month.IsNullOrEmpty())
                {
                    if (DataByMonth.TryGetValue(Month, out int value))
                    {
                        DataByMonth[Month]++;
                    }
                    else
                    {
                        DataByMonth.Add(Month, 1);
                    }
                }
            }

            if (DataByMonth.Count > 0)
            {
                foreach (KeyValuePair<string, int> data in DataByMonth)
                {
                    result += data.Value;
                }
                result /= DataByMonth.Count;
            }

            return result;
        }

        public static long GetAvgTimeByGame()
        {
            long result = 0;
            double count = 0;

            foreach (TitleList titleList in PluginDatabase.UserHltbData.TitlesList)
            {
                if (titleList.Completion != null && titleList.HltbUserData.TimeToBeat != 0)
                {
                    count++;
                    result += titleList.HltbUserData.TimeToBeat;
                }
            }

            if (count > 0)
            {
                result = (long)(result / count);
            }

            return result;
        }

        public static int GetCountGameBeatenBeforeTime()
        {
            return PluginDatabase.UserHltbData.TitlesList
                .Where(x => x.HltbUserData.TimeToBeat != 0 && x.Completion != null
                            && PluginDatabase.Get(x.GameId, true)?.GetData()?.GameHltbData?.TimeToBeat > x.HltbUserData?.TimeToBeat).Count();
        }

        public static int GetCountGameBeatenAfterTime()
        {
            return PluginDatabase.UserHltbData.TitlesList
                .Where(x => x.HltbUserData.TimeToBeat != 0 && x.Completion != null
                        && PluginDatabase.Get(x.GameId, true)?.GetData()?.GameHltbData?.TimeToBeat <= x.HltbUserData?.TimeToBeat).Count();
        }

        public static int GetCountGameBeatenReplays()
        {
            return GetCountMarkedAsReplay();
        }

        public static int GetCountGameRetired()
        {
            return PluginDatabase.UserHltbData.TitlesList.Where(x => x.IsRetired).Count();
        }

        /// <summary>
        /// Returns how many user titles belong to the given HowLongToBeat profile list.
        /// </summary>
        public static int GetCountByHltbListStatus(StatusType statusType)
        {
            if (PluginDatabase.UserHltbData?.TitlesList == null)
            {
                return 0;
            }

            return PluginDatabase.UserHltbData.TitlesList.Count(x => x.HasHltbListStatus(statusType));
        }

        /// <summary>
        /// Returns how many user titles have the "Mark as Replay" flag (played before).
        /// </summary>
        public static int GetCountMarkedAsReplay()
        {
            if (PluginDatabase.UserHltbData?.TitlesList == null)
            {
                return 0;
            }

            return PluginDatabase.UserHltbData.TitlesList.Count(x => x.IsReplay);
        }

        /// <summary>
        /// Returns how many user titles have the "DLC / Expansions Included" optional tag.
        /// </summary>
        public static int GetCountIncludesDlc()
        {
            if (PluginDatabase.UserHltbData?.TitlesList == null)
            {
                return 0;
            }

            return PluginDatabase.UserHltbData.TitlesList.Count(x => x.IsIncludesDlc);
        }
    }
}
