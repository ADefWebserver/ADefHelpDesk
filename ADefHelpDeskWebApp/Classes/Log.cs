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
// The above copyright notice and this permission notice shall be included in all copies or substantial portions of 
// the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO 
// THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE 
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF 
// CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER 
// DEALINGS IN THE SOFTWARE.
//
//
using ADefHelpDeskWebApp.Logging;
using System;

namespace ADefHelpDeskWebApp.Classes
{
    /// <summary>
    /// The two log writers every caller uses. They keep their old signatures, but
    /// now only add the row to a queue and return: logs live in Azure Table Storage,
    /// and writing one never fails the user's action. DefaultConnection is ignored.
    /// </summary>
    class Log
    {
        public Log() { }

        #region InsertLog
        public static void InsertLog(string DefaultConnection, int TaskID, int UserID, string LogDescription)
        {
            LogQueue.Enqueue(new TicketLogEntry(TaskID, UserID, "", Extensions.Left(LogDescription ?? "", 4000), DateTime.UtcNow));
        }
        #endregion

        #region InsertSystemLog
        public static void InsertSystemLog(string DefaultConnection, string LogType, string UserName, string LogMessage)
        {
            LogQueue.Enqueue(new SystemLogEntry(LogType ?? "", UserName ?? "", Extensions.Left(LogMessage ?? "", 4000), DateTime.UtcNow));
        }
        #endregion
    }
}
