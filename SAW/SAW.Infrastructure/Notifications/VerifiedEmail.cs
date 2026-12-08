using SAW.Domain.Entities;
using System.Linq.Expressions;

namespace SAW.Infrastructure.Notifications;
public static class VerifiedEmail
{
    // Historical verification tokens have no address snapshot. Do not invent current-email proof for a new contract.
    public static readonly Expression<Func<Account, bool>> CurrentEligible = a => a.AccountStatus == "ACTIVE"
        && (a.EmailVerificationTokens.Any(t => t.UsedAt != null && t.EmailSnapshot == a.Email)
            || a.AuditLogs.Any(x => x.ActionType == "EMAIL_VERIFIED_GOOGLE" && x.EntityName == "ACCOUNT" && x.Description == a.Email));
    public static readonly Expression<Func<Account, bool>> Eligible = a => a.AccountStatus == "ACTIVE"
        && (a.EmailVerificationTokens.Any(t => t.UsedAt != null)
            || a.AuditLogs.Any(x => x.ActionType == "EMAIL_VERIFIED_GOOGLE" && x.EntityName == "ACCOUNT" && x.Description == a.Email));
}
