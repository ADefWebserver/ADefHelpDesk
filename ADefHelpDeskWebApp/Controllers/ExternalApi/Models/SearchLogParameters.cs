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
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace AdefHelpDeskBase.Controllers.WebInterface
{
    public class SearchLogParameters
    {
        /// <summary>
        /// Plain text to find in the log message. (Before version 6 this was a LINQ expression.)
        /// </summary>
        public string searchString { get; set; }
        public int rowsPerPage { get; set; }
        /// <summary>
        /// Zero based. Honoured up to row 5,000; use continuation beyond that.
        /// </summary>
        public int pageNumber { get; set; }
        /// <summary>Optional. Only rows at or after this UTC time.</summary>
        public DateTime? fromUtc { get; set; }
        /// <summary>Optional. Only rows at or before this UTC time.</summary>
        public DateTime? toUtc { get; set; }
        /// <summary>Optional. Only rows of this log type.</summary>
        public string logType { get; set; }
        /// <summary>Optional. The continuation returned by the previous call.</summary>
        public string continuation { get; set; }
    }
}