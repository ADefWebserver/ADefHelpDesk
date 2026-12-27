//
// ADefHelpDesk.com
// Copyright (c) 2024
// by Michael Washington
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated 
// documentation files (the "Software"), to deal in the Software without restriction, including without limitation 
// the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and 
// to permit persons to whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or substantial portions 
// of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED 
// TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL 
// THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF 
// CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER 
// DEALINGS IN THE SOFTWARE.
//
//

using ADefHelpDeskWebApp.Logging;
using AdefHelpDeskBase.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.Controllers
{
    public class SystemLogController
    {
        /// <summary>How many reads may be spent on skipping to a page. Each one looks at up to MaxScanRows rows.</summary>
        private const int MaxSkipReads = 20;

        private readonly ILogStore _logStore;

        public SystemLogController(ILogStore logStore)
        {
            _logStore = logStore;
        }

        #region public Task<SystemLogSearchResult> SystemLogsAsync(SystemLogQuery query, string continuation)
        // The caller must check that the user is a Super Administrator
        public Task<SystemLogSearchResult> SystemLogsAsync(SystemLogQuery query, string continuation)
        {
            return SystemLogsMethodAsync(_logStore, query, continuation, 0);
        }
        #endregion

        // Methods

        #region public static async Task<SystemLogSearchResult> SystemLogsMethodAsync(ILogStore logStore, SystemLogQuery query, string continuation, int pageNumber, CancellationToken ct = default)
        /// <summary>
        /// System log rows, newest first. pageNumber (zero based) is honoured up to
        /// row 5,000; beyond that use the continuation that is returned.
        /// </summary>
        public static async Task<SystemLogSearchResult> SystemLogsMethodAsync(ILogStore logStore, SystemLogQuery query, string continuation, int pageNumber, CancellationToken ct = default)
        {
            SystemLogSearchResult objSystemLogSearchResult = new SystemLogSearchResult();
            objSystemLogSearchResult.SystemLogList = new List<DTOSystemLog>();
            objSystemLogSearchResult.totalRows = -1; // Unknown
            objSystemLogSearchResult.errorMessage = string.Empty;

            try
            {
                // Pages before the one asked for are read and skipped
                if (string.IsNullOrEmpty(continuation) && pageNumber > 0)
                {
                    int toSkip = (int)Math.Min((long)pageNumber * query.PageSize, TableLogStore.MaxScanRows);
                    int reads = 0;

                    while (toSkip > 0)
                    {
                        // A rare filter can match nothing in thousands of rows. Those reads are limited
                        // by their number, and never counted as rows skipped: that would shift the page.
                        if (++reads > MaxSkipReads)
                        {
                            objSystemLogSearchResult.errorMessage = "This page is too far back in the log to search with these filters. Choose a shorter period, or read from the first page using the continuation.";
                            return objSystemLogSearchResult;
                        }

                        var skipped = await logStore.ReadSystemAsync(query with { PageSize = Math.Min(toSkip, 1000) }, continuation, ct);
                        toSkip -= skipped.Rows.Count;
                        continuation = skipped.Continuation;

                        if (continuation == null)
                        {
                            // There is no such page
                            return objSystemLogSearchResult;
                        }
                    }
                }

                var page = await logStore.ReadSystemAsync(query, continuation, ct);

                foreach (var item in page.Rows)
                {
                    objSystemLogSearchResult.SystemLogList.Add(new DTOSystemLog
                    {
                        LogID = item.LegacyLogId,
                        LogType = item.LogType,
                        LogMessage = item.Message,
                        UserName = item.UserName ?? "",
                        CreatedDate = item.CreatedUtc.ToLocalTime()
                    });
                }

                objSystemLogSearchResult.continuation = page.Continuation;
            }
            catch (Exception ex)
            {
                objSystemLogSearchResult.errorMessage = "The log could not be read: " + ex.GetBaseException().Message;
            }

            return objSystemLogSearchResult;
        }
        #endregion
    }
}
