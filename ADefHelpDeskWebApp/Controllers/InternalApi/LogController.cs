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

using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Logging;
using AdefHelpDeskBase.Models;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.Controllers
{
    public class LogController
    {
        private IConfiguration _config { get; set; }
        private readonly ILogStore _logStore;

        public LogController(IConfiguration config, ILogStore logStore)
        {
            _config = config;
            _logStore = logStore;
        }

        #region public async Task<LogSearchResult> LogsAsync(int taskId, int pageSize, string continuation)
        /// <summary>
        /// A ticket's log, newest first. Pass the returned continuation to get the next rows.
        /// </summary>
        public async Task<LogSearchResult> LogsAsync(int taskId, int pageSize, string continuation)
        {
            LogSearchResult objLogSearchResult = new LogSearchResult();
            objLogSearchResult.LogList = new List<DTOLog>();
            objLogSearchResult.totalRows = -1; // Not known: Table Storage does not count
            objLogSearchResult.errorMessage = string.Empty;

            try
            {
                var page = await _logStore.ReadTicketAsync(taskId, pageSize, continuation);
                var names = new Dictionary<int, string>();

                foreach (var item in page.Rows)
                {
                    string userName = item.UserName;

                    if (string.IsNullOrEmpty(userName))
                    {
                        if (!names.TryGetValue(item.UserId, out userName))
                        {
                            DTOUser objDTOUser = (item.UserId > 0) ? UtilitySecurity.UserFromUserId(item.UserId, GetConnectionString()) : null;
                            userName = objDTOUser?.userName ?? "[Unauthenticated]";
                            names[item.UserId] = userName;
                        }
                    }

                    DateTime local = item.CreatedUtc.ToLocalTime();

                    objLogSearchResult.LogList.Add(new DTOLog
                    {
                        LogID = item.LegacyLogId,
                        TaskID = item.TaskId,
                        LogDescription = item.Description,
                        UserName = userName,
                        DateCreated = local.ToShortDateString() + ' ' + local.ToShortTimeString()
                    });
                }

                objLogSearchResult.continuation = page.Continuation;
            }
            catch (Exception ex)
            {
                objLogSearchResult.errorMessage = "The log could not be read: " + ex.GetBaseException().Message;
            }

            return objLogSearchResult;
        }
        #endregion

        // Utility

        #region private string GetConnectionString()
        private string GetConnectionString()
        {
            // Use this method to make sure we get the latest one
            string strConnectionString = "ERRROR:UNSET-CONECTION-STRING";

            try
            {
                strConnectionString = _config.GetConnectionString("DefaultConnection");
            }
            catch
            {
                // Do nothing
            }

            return strConnectionString;
        }
        #endregion
    }
}
