using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Controllers;
using ADefHelpDeskWebApp.Controllers.InternalApi;
using ADefHelpDeskWebApp.Models;
using AdefHelpDeskBase.Controllers;
using AdefHelpDeskBase.Models;
using Microsoft.Extensions.Configuration;
using System.Text;

namespace ADefHelpDeskWebApp.Tests;

[Collection("sql")]
public class SecurityTests(SqlServerFixture sql)
{
    private static string Text(DTOFile file) => Encoding.UTF8.GetString(file.Buffer);

    private static DTOFileParameter Ask(int taskId, string password, int detailId, int attachmentId) => new()
    {
        taskId = taskId,
        ticketPassword = password,
        detailId = detailId,
        attachmentID = attachmentId,
        portalId = -1,
    };

    [Fact]
    public async Task Attachment_requires_matching_ticket_and_detail()
    {
        string db = await sql.CreateDatabaseAsync();
        string folder = Path.Combine(Path.GetTempPath(), "adhd-tests-" + Guid.NewGuid().ToString("N"));

        var ticketA = TestData.AddTicket(db);
        var detailA = TestData.AddDetail(db, ticketA.TaskId);
        var fileA = TestData.AddAttachment(db, detailA.DetailId, folder, "secret of A");

        var ticketB = TestData.AddTicket(db);
        var detailB = TestData.AddDetail(db, ticketB.TaskId);
        var fileB = TestData.AddAttachment(db, detailB.DetailId, folder, "secret of B");
        var detailB2 = TestData.AddDetail(db, ticketB.TaskId);

        // Both callers: the ticket link (page endpoint) and the external API
        foreach (var caller in new[] { FileCaller.TicketLink, FileCaller.Api, FileCaller.Staff })
        {
            DTOFile Get(DTOFileParameter p) => FilesController.ReturnFileMethod(p, TestPaths.SystemFiles, db, caller);

            // The matching one downloads
            Assert.Equal("secret of A", Text(Get(Ask(ticketA.TaskId, ticketA.TicketPassword, detailA.DetailId, fileA.AttachmentId))));
            Assert.Equal("secret of B", Text(Get(Ask(ticketB.TaskId, ticketB.TicketPassword, detailB.DetailId, fileB.AttachmentId))));

            // The advisory: my own ticket and password, someone else's detail and attachment
            Assert.Equal("MissingFile.html", Get(Ask(ticketA.TaskId, ticketA.TicketPassword, detailB.DetailId, fileB.AttachmentId)).FileName);
            // My ticket and detail, someone else's attachment
            Assert.Equal("MissingFile.html", Get(Ask(ticketA.TaskId, ticketA.TicketPassword, detailA.DetailId, fileB.AttachmentId)).FileName);
            // Right ticket, wrong detail of the same ticket
            Assert.Equal("MissingFile.html", Get(Ask(ticketB.TaskId, ticketB.TicketPassword, detailB2.DetailId, fileB.AttachmentId)).FileName);
            // Wrong password, empty password
            Assert.Equal("MissingFile.html", Get(Ask(ticketA.TaskId, "wrong", detailA.DetailId, fileA.AttachmentId)).FileName);
            Assert.Equal("MissingFile.html", Get(Ask(ticketA.TaskId, "", detailA.DetailId, fileA.AttachmentId)).FileName);
            Assert.Equal("MissingFile.html", Get(Ask(ticketA.TaskId, null!, detailA.DetailId, fileA.AttachmentId)).FileName);
        }
    }

    [Fact]
    public async Task Hidden_comment_file_needs_staff_or_api()
    {
        string db = await sql.CreateDatabaseAsync();
        string folder = Path.Combine(Path.GetTempPath(), "adhd-tests-" + Guid.NewGuid().ToString("N"));

        var ticket = TestData.AddTicket(db);
        var hidden = TestData.AddDetail(db, ticket.TaskId, detailType: "Comment");
        var file = TestData.AddAttachment(db, hidden.DetailId, folder, "staff only");
        var ask = Ask(ticket.TaskId, ticket.TicketPassword, hidden.DetailId, file.AttachmentId);

        Assert.Equal("MissingFile.html", FilesController.ReturnFileMethod(ask, TestPaths.SystemFiles, db, FileCaller.TicketLink).FileName);
        Assert.Equal("staff only", Text(FilesController.ReturnFileMethod(ask, TestPaths.SystemFiles, db, FileCaller.Staff)));
        Assert.Equal("staff only", Text(FilesController.ReturnFileMethod(ask, TestPaths.SystemFiles, db, FileCaller.Api)));
    }

    [Fact]
    public void System_file_paths_stay_inside_the_folder()
    {
        string root = TestPaths.SystemFiles;

        Assert.NotNull(FileUtility.ContainedPath(root, "PrivacyStatement.txt"));
        Assert.Null(FileUtility.ContainedPath(root, @"..\appsettings.json"));
        Assert.Null(FileUtility.ContainedPath(root, "../appsettings.json"));
        Assert.Null(FileUtility.ContainedPath(root, @"sub\..\..\appsettings.json"));
        Assert.Null(FileUtility.ContainedPath(root, @"C:\Windows\win.ini"));
        Assert.Null(FileUtility.ContainedPath(root, "/etc/passwd"));
        Assert.Null(FileUtility.ContainedPath(root, ""));
        Assert.Null(FileUtility.ContainedPath(root, null!));

        // Reading: inside works, outside returns nothing
        var inside = FilesController.GetFileContentMethod(new DTONode { data = "MissingFile.html" }, root);
        Assert.True(inside.isSuccess);

        var outside = FilesController.GetFileContentMethod(new DTONode { data = @"..\ADefHelpDeskWebApp.dll" }, root);
        Assert.False(outside.isSuccess);
        Assert.True(string.IsNullOrEmpty(outside.message));
    }

    [Fact]
    public async Task Hidden_comment_is_never_emailed()
    {
        string db = await sql.CreateDatabaseAsync();
        var requester = TestData.AddUser(db, "customer1");
        var staff = TestData.AddUser(db, "staff1", superUser: true);
        var ticket = TestData.AddTicket(db, requesterUserId: requester.UserId);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = db })
            .Build();
        var controller = new UploadTaskController(config, null!, null!);

        var sent = new List<string>();
        Email.TestSink = (to, subject, body) => { lock (sent) { sent.Add(to); } };

        try
        {
            DTOTask Comment(string type) => new()
            {
                taskId = ticket.TaskId,
                ticketPassword = ticket.TicketPassword,
                sendEmails = true,
                colDTOTaskDetail = new List<DTOTaskDetail>
                {
                    new() { detailId = -1, detailType = type, description = "text", sendEmails = true, startTime = "", stopTime = "" }
                }
            };

            // Hidden comment by staff, with email on
            var hidden = controller.InsertUpdateTaskDetailMethod(db, "http://localhost/", TestPaths.ContentRoot,
                Comment("Comment"), null!, staff.Username, staff.UserId, true, true, staff.Username, true);
            Assert.True(hidden.isSuccess, hidden.message);
            Assert.DoesNotContain(requester.Email, sent);

            // Visible comment by staff still reaches the requester
            var visible = controller.InsertUpdateTaskDetailMethod(db, "http://localhost/", TestPaths.ContentRoot,
                Comment("Comment - Visible"), null!, staff.Username, staff.UserId, true, true, staff.Username, true);
            Assert.True(visible.isSuccess, visible.message);
            Assert.Contains(requester.Email, sent);

            // A customer's new comment notifies the team (no role assigned: the superusers)
            sent.Clear();
            var mine = controller.InsertUpdateTaskDetailMethod(db, "http://localhost/", TestPaths.ContentRoot,
                Comment("Comment - Visible"), null!, requester.Username, requester.UserId, false, false, requester.Username, true);
            Assert.True(mine.isSuccess, mine.message);
            Assert.Contains(staff.Email, sent);
        }
        finally
        {
            Email.TestSink = null;
        }
    }

    [Fact]
    public void Html_is_cleaned()
    {
        string dirty = "<p onclick=\"steal()\">Hello <b>bold</b> <a href=\"javascript:alert(1)\">x</a>"
            + "<a href=\"https://example.test/a\">ok</a><script>alert(1)</script>"
            + "<img src=\"x\" onerror=\"alert(1)\"><iframe src=\"https://example.test\"></iframe>"
            + "<ul><li>one</li></ul></p>";

        string clean = HtmlCleaner.Clean(dirty);

        Assert.DoesNotContain("script", clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick", clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror", clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("iframe", clean, StringComparison.OrdinalIgnoreCase);

        // Formatting is kept
        Assert.Contains("<b>bold</b>", clean);
        Assert.Contains("<li>one</li>", clean);
        Assert.Contains("https://example.test/a", clean);
        Assert.Equal("", HtmlCleaner.Clean(null!));
    }

    [Fact]
    public async Task Search_values_are_checked()
    {
        Assert.Equal("", SearchValues.Status("New' OR 1=1 --"));
        Assert.Equal("On Hold", SearchValues.Status("on hold"));
        Assert.Equal("", SearchValues.Status("ALL"));
        Assert.Equal("", SearchValues.Priority("Urgent'; DROP TABLE x;--"));
        Assert.Equal("High", SearchValues.Priority("High"));
        Assert.Equal("", SearchValues.SortField("1; DROP TABLE ADefHelpDesk_Tasks"));
        Assert.Equal("ADefHelpDesk_Tasks.TaskID", SearchValues.SortField("taskId"));
        Assert.Equal("asc", SearchValues.SortOrder("asc; DROP TABLE x"));
        Assert.Equal("desc", SearchValues.SortOrder("DESC"));
        Assert.Equal("", SearchValues.Date("'); DROP TABLE x;--"));
        Assert.Equal("2026.01.31", SearchValues.Date("2026-01-31"));
        Assert.Equal(0, SearchValues.RoleId("1 OR 1=1"));

        // Through the real search: unknown values are ignored, nothing is thrown,
        // and the table is still there afterwards
        string db = await sql.CreateDatabaseAsync();
        TestData.AddTicket(db, status: "New");
        TestData.AddTicket(db, status: "Resolved");

        var result = TaskController.SearchTasks(new SearchTaskParameters
        {
            searchText = "",
            status = "New'; DELETE FROM ADefHelpDesk_Tasks; --",
            priority = "x' OR '1'='1",
            sortField = "(SELECT 1); DELETE FROM ADefHelpDesk_Tasks",
            sortOrder = "asc; DELETE FROM ADefHelpDesk_Tasks",
            createdDate = "x'); DELETE FROM ADefHelpDesk_Tasks; --",
            dueDate = "",
            assignedRoleId = "0; DELETE FROM ADefHelpDesk_Tasks",
            selectedTreeNodes = new List<int>(),
            rowsPerPage = 10,
            pageNumber = 1,
        }, 0, 1, db);

        Assert.Equal("", result.errorMessage);
        Assert.Equal(2, result.totalRows);

        var onlyNew = TaskController.SearchTasks(new SearchTaskParameters
        {
            searchText = "", status = "New", priority = "ALL", sortField = "status", sortOrder = "desc",
            selectedTreeNodes = new List<int>(), rowsPerPage = 10, pageNumber = 1,
        }, 0, 1, db);

        Assert.Equal(1, onlyNew.totalRows);
    }
}
