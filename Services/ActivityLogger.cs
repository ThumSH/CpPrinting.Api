using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using CpPrinting.Api.Data;
using CpPrinting.Api.Models;

namespace CpPrinting.Api.Services
{
    public class ActivityLogger
    {
        private readonly AppDbContext _context;

        public ActivityLogger(AppDbContext context)
        {
            _context = context;
        }

        /// <summary>
        /// Log an activity from an HTTP context (extracts user from JWT claims).
        /// Stores actor identity is resolved from the authenticated session rather
        /// than trusting a freely editable browser header.
        /// </summary>
        public async Task Log(ClaimsPrincipal user, HttpContext httpContext, string action, string entity, string entityId, string description)
        {
            var userId = user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                         ?? user.FindFirst("sub")?.Value
                         ?? "unknown";
            var userName = user.FindFirst(ClaimTypes.Name)?.Value ?? "unknown";
            var userRole = user.FindFirst(ClaimTypes.Role)?.Value ?? "unknown";
            var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            // The browser-supplied X-Operator-Name header must never decide
            // whose activity is credited. Resolve through a verified session.
            var sessionId = httpContext.Request.Headers["X-Session-Id"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                var session = await _context.UserSessions.AsNoTracking().FirstOrDefaultAsync(s =>
                    s.Id == sessionId && s.UserId == userId && s.UserRole == userRole && s.IsActive);
                if (session != null)
                {
                    var assigned = await _context.UserSessionEvents.AsNoTracking().AnyAsync(e =>
                        e.SessionId == sessionId && e.EventType == "OperatorSelected");
                    if (assigned)
                        userName = $"{session.UserName} ({userName})";
                }
            }
            // Older clients without a verified session are recorded under the
            // account (unattributed), not falsely attributed to a person.

            var log = new ActivityLog
            {
                UserId = userId,
                UserName = userName,
                UserRole = userRole,
                Action = action,
                Entity = entity,
                EntityId = entityId,
                Description = description,
                Timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"),
                IpAddress = ip,
            };

            _context.ActivityLogs.Add(log);
            await _context.SaveChangesAsync();
        }

        /// <summary>
        /// Log a login event (before JWT is issued, so we pass details directly).
        /// </summary>
        public async Task LogLogin(string userId, string userName, string userRole, string ip)
        {
            var log = new ActivityLog
            {
                UserId = userId,
                UserName = userName,
                UserRole = userRole,
                Action = "Login",
                Entity = "Auth",
                EntityId = userId,
                Description = $"{userName} ({userRole}) logged in",
                Timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"),
                IpAddress = ip,
            };

            _context.ActivityLogs.Add(log);
            await _context.SaveChangesAsync();
        }
    }
}
