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
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace AdefHelpDeskBase.Models
{
    public class SearchTaskParameters
    {
        public string id { get; set; }
        public string userId { get; set; }
        /// <summary>
        /// Staff only: return the tickets of the roles the caller belongs to, plus unassigned
        /// ones the AI is not still answering. False returns every ticket, as before.
        /// </summary>
        public bool myDepartments { get; set; }
        public string searchText { get; set; }
        public string status { get; set; }
        public string priority { get; set; }
        public string createdDate { get; set; }
        public string dueDate { get; set; }
        public string assignedRoleId { get; set; }
        public List<int> selectedTreeNodes { get; set; }
        public string sortOrder { get; set; }
        public string sortField { get; set; }
        public int rowsPerPage { get; set; }
        public int pageNumber { get; set; }
    }
}
