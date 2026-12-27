#nullable enable
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.NextGen.Ai;
using ADefHelpDeskWebApp.Upgrade;
using AdefHelpDeskBase.Models;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen
{
    /// <summary>
    /// Background work: sends the email outbox with retries, stores AI log records that
    /// were kept back, closes idle conversations and runs the weekly insights job.
    /// Every item is claimed with a conditional update or a lock, so several servers
    /// never repeat each other's work. It waits while an upgrade is pending.
    /// </summary>
    public sealed class NextGenWorker : BackgroundService
    {
        private static readonly TimeSpan Tick = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan IdleEvery = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan InsightsEvery = TimeSpan.FromHours(1);

        private readonly IDbContextFactory<ADefHelpDeskContext> _db;
        private readonly NextGenSettings _settings;
        private readonly TicketLifecycle _lifecycle;
        private readonly AiLogWriter _aiLog;
        private readonly UpgradeGate _gate;
        private readonly IConfiguration _config;
        private readonly ILogger<NextGenWorker> _logger;
        private readonly Staff.InsightsJob? _insights;

        public NextGenWorker(IDbContextFactory<ADefHelpDeskContext> db, NextGenSettings settings, TicketLifecycle lifecycle,
            AiLogWriter aiLog, UpgradeGate gate, IConfiguration config, ILogger<NextGenWorker> logger, Staff.InsightsJob? insights = null)
        {
            _db = db;
            _settings = settings;
            _lifecycle = lifecycle;
            _aiLog = aiLog;
            _gate = gate;
            _config = config;
            _logger = logger;
            _insights = insights;
        }

        private string Connection => _config.GetConnectionString("DefaultConnection")!;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            DateTime lastIdle = DateTime.MinValue;
            DateTime lastInsights = DateTime.MinValue;

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(Tick, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (!_gate.IsReady)
                {
                    continue;
                }

                try
                {
                    await SendOutboxAsync(stoppingToken);
                    await _aiLog.FlushPendingAsync(stoppingToken);

                    if (DateTime.UtcNow - lastIdle >= IdleEvery)
                    {
                        lastIdle = DateTime.UtcNow;
                        await CloseIdleAsync(stoppingToken);
                    }

                    if (_insights != null && DateTime.UtcNow - lastInsights >= InsightsEvery)
                    {
                        lastInsights = DateTime.UtcNow;
                        await _insights.RunIfDueAsync(stoppingToken);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "The background worker will try again on its next round.");
                }
            }
        }

        // ---- Outbox -----------------------------------------------------------

        /// <summary>
        /// Claims one due email, or returns null when there is none. Rows locked by another server
        /// (or by a server that crashed less than 5 minutes ago) are skipped.
        /// </summary>
        private async Task<long?> ClaimEmailAsync(CancellationToken ct)
        {
            DateTime now = DateTime.UtcNow;

            await using var conn = new SqlConnection(Connection);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand(@"
UPDATE TOP (1) ADefHelpDesk_Outbox
SET LockedUntilUtc = @lock
OUTPUT inserted.OutboxID
WHERE State = 'Pending' AND NextAttemptUtc <= @now AND (LockedUntilUtc IS NULL OR LockedUntilUtc < @now)", conn);
            cmd.Parameters.AddWithValue("@lock", now.AddMinutes(Outbox.LeaseMinutes));
            cmd.Parameters.AddWithValue("@now", now);
            return await cmd.ExecuteScalarAsync(ct) as long?;
        }

        /// <summary>Claims due emails and sends them. Returns how many were handled.</summary>
        public async Task<int> SendOutboxAsync(CancellationToken ct = default)
        {
            int handled = 0;

            // Each email is claimed just before it is sent. Claiming them all at once would let the
            // locks of the last ones run out behind a slow mail server, and they would be sent twice.
            while (handled < Outbox.MaxPerRound && await ClaimEmailAsync(ct) is { } id)
            {
                handled++;

                await using var context = await _db.CreateDbContextAsync(ct);
                var row = await context.AdefHelpDeskOutbox.FirstOrDefaultAsync(x => x.OutboxId == id && x.State == OutboxState.Pending, ct);
                if (row == null)
                {
                    continue;
                }

                string password = "";
                if (row.TaskId.HasValue)
                {
                    password = await context.AdefHelpDeskTasks.AsNoTracking().Where(x => x.TaskId == row.TaskId.Value)
                        .Select(x => x.TicketPassword).FirstOrDefaultAsync(ct) ?? "";
                }

                string header = row.TaskId.HasValue ? $"{row.TaskId}-{password}" : "";
                string error = await Email.SendMailWithNameAsync(Connection, row.ToEmail, row.ToName, row.FromName, header, row.Subject, row.BodyHtml);

                row.Attempts++;
                row.LockedUntilUtc = null;

                if (error == "")
                {
                    // A crash between sending and this save can send an email twice. That is accepted over losing one.
                    row.State = OutboxState.Sent;
                    row.LastError = null;
                    await context.SaveChangesAsync(ct);
                    Log.InsertSystemLog(Connection, Constants.EmailSent, "", $"Email sent to {row.ToEmail}: {row.Subject}");
                    continue;
                }

                row.LastError = error.Length > 1000 ? error.Substring(0, 1000) : error;

                if (row.Attempts >= Outbox.MaxAttempts)
                {
                    row.State = OutboxState.Failed;

                    // Warn on the ticket, in a comment only staff see
                    if (row.TaskId.HasValue && await context.AdefHelpDeskTasks.AnyAsync(x => x.TaskId == row.TaskId.Value, ct))
                    {
                        context.AdefHelpDeskTaskDetails.Add(new AdefHelpDeskTaskDetails
                        {
                            TaskId = row.TaskId.Value,
                            DetailType = DetailTypes.Hidden,
                            InsertDate = DateTime.Now,
                            UserId = 0,
                            ContentType = Constants.HTML,
                            Description = MarkdownRenderer.TextToHtml(
                                $"Warning: an email to {row.ToEmail} (\"{row.Subject}\") could not be sent after {Outbox.MaxAttempts} attempts. Last error: {row.LastError}"),
                        });
                    }

                    Log.InsertSystemLog(Connection, Constants.EmailError, "", $"Email to {row.ToEmail} failed {Outbox.MaxAttempts} times and was given up: {row.LastError}");
                }
                else
                {
                    row.NextAttemptUtc = DateTime.UtcNow.AddMinutes(Outbox.RetryMinutes[Math.Min(row.Attempts - 1, Outbox.RetryMinutes.Length - 1)]);
                }

                await context.SaveChangesAsync(ct);
            }

            return handled;
        }

        // ---- Idle conversations ------------------------------------------------

        /// <summary>
        /// Conversations idle for the configured hours are closed (if the AI had answered)
        /// or escalated. With the mode switched off, every chatting conversation is escalated.
        /// </summary>
        public async Task<int> CloseIdleAsync(CancellationToken ct = default)
        {
            var options = await _settings.GetAsync(ct);
            DateTime idleBefore = DateTime.UtcNow.AddHours(-options.IdleCloseHours);
            List<int> ids;

            await using (var context = await _db.CreateDbContextAsync(ct))
            {
                var query = context.AdefHelpDeskAiTicket.AsNoTracking().Where(x => x.State == AiTicketState.Chatting);

                if (options.Enabled)
                {
                    query = query.Where(x => x.LastActivityUtc < idleBefore);
                }

                ids = await query.OrderBy(x => x.LastActivityUtc).Select(x => x.TaskId).Take(100).ToListAsync(ct);
            }

            int handled = 0;

            foreach (int taskId in ids)
            {
                bool done = options.Enabled
                    ? await _lifecycle.HandleIdleAsync(taskId, idleBefore, ct)
                    : await _lifecycle.EscalateAsync(taskId, EscalateReason.ModeOff, ct);

                if (done)
                {
                    handled++;
                }
            }

            return handled;
        }
    }
}
