using AdefHelpDeskBase.Models.DataContext;

namespace ADefHelpDeskWebApp.Tests;

public static class TestData
{
    public static AdefHelpDeskUsers AddUser(string connection, string userName, bool superUser = false)
    {
        using var context = SqlServerFixture.Context(connection);
        var user = new AdefHelpDeskUsers
        {
            Username = userName,
            FirstName = userName,
            LastName = "Test",
            Email = userName + "@example.test",
            IsSuperUser = superUser,
            Password = "x",
        };
        context.AdefHelpDeskUsers.Add(user);
        context.SaveChanges();
        return user;
    }

    public static AdefHelpDeskTasks AddTicket(string connection, int requesterUserId = -1, string status = "New", int roleId = -1, string description = "Test ticket")
    {
        using var context = SqlServerFixture.Context(connection);
        var task = new AdefHelpDeskTasks
        {
            PortalId = -1,
            Description = description,
            Status = status,
            Priority = "Normal",
            CreatedDate = DateTime.Now,
            AssignedRoleId = roleId,
            TicketPassword = Guid.NewGuid().ToString("N"),
            RequesterUserId = requesterUserId,
            RequesterName = "Requester",
            RequesterEmail = "requester@example.test",
            RequesterPhone = "",
        };
        context.AdefHelpDeskTasks.Add(task);
        context.SaveChanges();
        return task;
    }

    public static AdefHelpDeskTaskDetails AddDetail(string connection, int taskId, string detailType = "Comment - Visible", string description = "Comment", int userId = -1)
    {
        using var context = SqlServerFixture.Context(connection);
        var detail = new AdefHelpDeskTaskDetails
        {
            TaskId = taskId,
            DetailType = detailType,
            InsertDate = DateTime.Now,
            UserId = userId,
            Description = description,
        };
        context.AdefHelpDeskTaskDetails.Add(detail);
        context.SaveChanges();
        return detail;
    }

    /// <summary>Adds an attachment row and writes its file to a temporary folder.</summary>
    public static AdefHelpDeskAttachments AddAttachment(string connection, int detailId, string folder, string content)
    {
        Directory.CreateDirectory(folder);
        string fileName = Guid.NewGuid().ToString("N") + ".txt";
        File.WriteAllText(Path.Combine(folder, fileName), content);

        using var context = SqlServerFixture.Context(connection);
        var attachment = new AdefHelpDeskAttachments
        {
            DetailId = detailId,
            AttachmentPath = folder + Path.DirectorySeparatorChar,
            FileName = fileName,
            OriginalFileName = "original.txt",
            UserId = -1,
        };
        context.AdefHelpDeskAttachments.Add(attachment);
        context.SaveChanges();
        return attachment;
    }
}
