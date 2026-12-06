using DbAccessManager.Data;

namespace DbAccessManager.Services.Email;

public static class EmailTemplateKeys
{
    // Credentials (manual send only)
    public const string UserWelcomeCredentials = "UserWelcomeCredentials";
    public const string PasswordResetCredentials = "PasswordResetCredentials";

    // Access & Scripts (existing + request expiration)
    public const string AccessRequestSubmitted = "AccessRequestSubmitted";
    public const string AccessRequestApproved = "AccessRequestApproved";
    public const string AccessRequestRejected = "AccessRequestRejected";
    public const string ScriptRequestSubmitted = "ScriptRequestSubmitted";
    public const string ScriptRequestApproved = "ScriptRequestApproved";
    public const string ScriptRequestRejected = "ScriptRequestRejected";
    public const string ScriptExecuted = "ScriptExecuted";
    public const string ScriptFailed = "ScriptFailed";
    public const string AccessExpiringSoon = "AccessExpiringSoon";
    public const string AccessRequestExpired = "AccessRequestExpired";

    // Direct Access & Account Lifecycle
    public const string DirectAccessChanged = "DirectAccessChanged";
    public const string WorkspaceMembershipChanged = "WorkspaceMembershipChanged";
    public const string AccountStatusChanged = "AccountStatusChanged";
    public const string AccountExpiringSoon = "AccountExpiringSoon";

    // Security & Execution Alerts
    public const string PasswordChanged = "PasswordChanged";
    public const string AccountLockoutAlert = "AccountLockoutAlert";
    public const string SecurityQueryDenied = "SecurityQueryDenied";
    public const string ProductionWriteExecuted = "ProductionWriteExecuted";

    // Monitoring & Platform
    public const string DatabaseOffline = "DatabaseOffline";
    public const string DatabaseOnline = "DatabaseOnline";
    public const string WorkspaceLifecycleAlert = "WorkspaceLifecycleAlert";
    public const string TestEmail = "TestEmail";
}

public sealed record EmailTokenInfo(string Token, string Description);

public sealed record EmailTemplateDefinition(
    EmailTemplate Blueprint,
    IReadOnlyList<EmailTokenInfo> Variables,
    IReadOnlyDictionary<string, string> SampleTokens);

public static class EmailTemplateDefaults
{
    private static readonly EmailTokenInfo[] CommonTokens =
    [
        new("WorkspaceName", "Active workspace or platform name"),
        new("AppUrl", "Resolved Query Gate sign-in or action link"),
        new("TimestampUtc", "Event timestamp in UTC")
    ];

    public static readonly IReadOnlyList<string> Categories =
    [
        "Credentials",
        "Access & Scripts",
        "Direct Access & Lifecycle",
        "Security & Auth",
        "Monitoring & Platform"
    ];

    public static readonly IReadOnlyList<string> BadgeTones =
    [
        "brand",
        "ok",
        "warn",
        "bad",
        "info"
    ];

    public static IReadOnlyList<EmailTemplateDefinition> All { get; } = BuildAll();

    private static readonly Dictionary<string, EmailTemplateDefinition> ByKey =
        All.ToDictionary(d => d.Blueprint.TemplateKey, StringComparer.OrdinalIgnoreCase);

    public static EmailTemplateDefinition? Find(string templateKey) =>
        ByKey.TryGetValue(templateKey, out var def) ? def : null;

    public static EmailTemplate CreateDefaultEntity(string templateKey)
    {
        var def = Find(templateKey) ?? throw new ArgumentException($"Unknown email template '{templateKey}'.", nameof(templateKey));
        return Clone(def.Blueprint);
    }

    public static EmailTemplate Clone(EmailTemplate source) => new()
    {
        Id = source.Id,
        TemplateKey = source.TemplateKey,
        Category = source.Category,
        DisplayName = source.DisplayName,
        Description = source.Description,
        IsEnabled = source.IsEnabled,
        UseCustomHtml = source.UseCustomHtml,
        SubjectTemplate = source.SubjectTemplate,
        PreheaderTemplate = source.PreheaderTemplate,
        BadgeText = source.BadgeText,
        BadgeTone = source.BadgeTone,
        HeadlineTemplate = source.HeadlineTemplate,
        BodyTemplate = source.BodyTemplate,
        CtaLabel = source.CtaLabel,
        CtaUrlTemplate = source.CtaUrlTemplate,
        FooterNote = source.FooterNote,
        CustomHtmlBody = source.CustomHtmlBody,
        PlainTextTemplate = source.PlainTextTemplate,
        UpdatedAt = source.UpdatedAt,
        UpdatedBy = source.UpdatedBy
    };

    private static List<EmailTemplateDefinition> BuildAll() =>
    [
        // --- 1. Credentials (Manual Trigger) ---
        Def(
            key: EmailTemplateKeys.UserWelcomeCredentials,
            category: "Credentials",
            name: "New User Welcome & Credentials",
            description: "Manually sent when an administrator clicks Send via email after creating a new user or operator.",
            badgeText: "CREDENTIALS",
            badgeTone: "brand",
            subject: "[Query Gate] Your account for {{WorkspaceName}} is ready",
            preheader: "Your Query Gate account has been provisioned with a temporary password.",
            headline: "Welcome to Query Gate",
            body: """
                Hello {{UserDisplayName}},

                An administrator ({{ActorEmail}}) has created your Query Gate account for **{{WorkspaceName}}**.

                [details]
                Email / Username: {{UserEmail}}
                Workspace: {{WorkspaceName}}
                Assigned Role: {{AssignedRole}}
                [/details]

                Use the temporary password below for your first sign-in. You will be required to set a new password immediately after signing in.

                [secret]{{TemporaryPassword}}[/secret]

                If you were not expecting this account or have trouble signing in, contact your workspace administrator.
                """,
            ctaLabel: "Sign in to Query Gate",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Never forward temporary credentials in public chat channels. This password expires once changed at first sign-in.",
            vars:
            [
                new("UserDisplayName", "Recipient display name"),
                new("UserEmail", "Recipient sign-in email"),
                new("AssignedRole", "Assigned workspace or platform role"),
                new("TemporaryPassword", "Generated one-time temporary password"),
                new("ActorEmail", "Administrator who created the account"),
                new("ActionUrl", "Direct link to sign in")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["UserDisplayName"] = "Alice Morgan",
                ["UserEmail"] = "alice.morgan@acme.com",
                ["AssignedRole"] = "Developer",
                ["TemporaryPassword"] = "Qg#9kL!mP2xR7vT4",
                ["ActorEmail"] = "admin@acme.com",
                ["ActionUrl"] = "https://querygate.acme.com/Account/Login",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.PasswordResetCredentials,
            category: "Credentials",
            name: "Admin Password Reset & Credentials",
            description: "Manually sent when an administrator resets a user's password and clicks Send via email.",
            badgeText: "PASSWORD RESET",
            badgeTone: "warn",
            subject: "[Query Gate] Temporary password issued for your account",
            preheader: "An administrator reset your Query Gate password.",
            headline: "Your password was reset",
            body: """
                Hello {{UserDisplayName}},

                An administrator ({{ActorEmail}}) has issued a temporary password reset for your Query Gate account (**{{UserEmail}}**).

                [details]
                Account: {{UserEmail}}
                Reset By: {{ActorEmail}}
                Reset At (UTC): {{TimestampUtc}}
                [/details]

                Sign in using the temporary password below. You will be prompted to choose a new personal password right away.

                [secret]{{TemporaryPassword}}[/secret]

                If you did not request this password reset, notify your administrator immediately.
                """,
            ctaLabel: "Sign in & change password",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Your previous password is no longer valid. Change this temporary password immediately after signing in.",
            vars:
            [
                new("UserDisplayName", "Recipient display name"),
                new("UserEmail", "Recipient sign-in email"),
                new("TemporaryPassword", "Generated temporary password"),
                new("ActorEmail", "Administrator who triggered the reset"),
                new("ActionUrl", "Direct link to sign in")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["UserDisplayName"] = "Alice Morgan",
                ["UserEmail"] = "alice.morgan@acme.com",
                ["TemporaryPassword"] = "Tr@4vN!8qW3zB6mK",
                ["ActorEmail"] = "admin@acme.com",
                ["ActionUrl"] = "https://querygate.acme.com/Account/Login",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        // --- 2. Access & Scripts ---
        Def(
            key: EmailTemplateKeys.AccessRequestSubmitted,
            category: "Access & Scripts",
            name: "New Access Request Submitted",
            description: "Sent to workspace administrators when a user submits a database access request.",
            badgeText: "ACTION REQUIRED",
            badgeTone: "info",
            subject: "[Query Gate] Access request from {{RequesterName}} on {{DatabaseName}}",
            preheader: "{{RequesterName}} requested {{Permissions}} on {{DatabaseName}}.",
            headline: "New database access request",
            body: """
                **{{RequesterName}}** submitted a request for database permissions in **{{WorkspaceName}}**.

                [details]
                Requester: {{RequesterName}}
                Database: {{DatabaseName}} ({{Environment}})
                Permissions: {{Permissions}}
                Object Scope: {{Scope}}
                Requested Duration: {{Duration}}
                Ticket: {{Ticket}}
                [/details]

                **Justification**
                [code]{{Justification}}[/code]

                Review and approve or reject this request in the Approvals queue.
                """,
            ctaLabel: "Review access request",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Pending requests expire automatically after 14 days if not reviewed.",
            vars:
            [
                new("RequesterName", "User requesting access"),
                new("DatabaseName", "Target database name"),
                new("Environment", "Database environment (Prod, QA, Dev)"),
                new("Permissions", "Requested permission codes"),
                new("Scope", "Schema/object scope or All objects"),
                new("Duration", "Requested access duration"),
                new("Ticket", "Optional ticket or change ID"),
                new("Justification", "Requester justification text"),
                new("ActionUrl", "Link to Approvals page")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["RequesterName"] = "alice.morgan@acme.com",
                ["DatabaseName"] = "OrdersDB",
                ["Environment"] = "Production",
                ["Permissions"] = "SELECT, EXPORT",
                ["Scope"] = "dbo.Orders",
                ["Duration"] = "8 hours",
                ["Ticket"] = "INC-4921",
                ["Justification"] = "Investigating duplicate fulfillment rows for customer support ticket INC-4921.",
                ["ActionUrl"] = "https://querygate.acme.com/admin/approvals",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.AccessRequestApproved,
            category: "Access & Scripts",
            name: "Access Request Approved",
            description: "Sent to the requester when an administrator approves a database access request.",
            badgeText: "APPROVED",
            badgeTone: "ok",
            subject: "[Query Gate] Access approved on {{DatabaseName}}",
            preheader: "Your request for {{Permissions}} on {{DatabaseName}} was approved.",
            headline: "Database access approved",
            body: """
                Your access request in **{{WorkspaceName}}** has been approved by **{{ReviewerName}}**.

                [details]
                Database: {{DatabaseName}} ({{Environment}})
                Permissions: {{Permissions}}
                Object Scope: {{Scope}}
                Expires At (UTC): {{ExpiresAt}}
                Reviewer Comment: {{Comment}}
                [/details]

                You can open the Query Workspace now to run authorized queries within your granted scope.
                """,
            ctaLabel: "Open Query Workspace",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "All queries executed under this grant are recorded in the immutable audit trail.",
            vars:
            [
                new("DatabaseName", "Target database name"),
                new("Environment", "Database environment"),
                new("Permissions", "Granted permission codes"),
                new("Scope", "Object scope"),
                new("ExpiresAt", "Grant expiration timestamp"),
                new("ReviewerName", "Administrator who approved"),
                new("Comment", "Optional reviewer note"),
                new("ActionUrl", "Link to My Access or Query Workspace")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["DatabaseName"] = "OrdersDB",
                ["Environment"] = "Production",
                ["Permissions"] = "SELECT, EXPORT",
                ["Scope"] = "dbo.Orders",
                ["ExpiresAt"] = "2026-12-06 19:30:00Z",
                ["ReviewerName"] = "admin@acme.com",
                ["Comment"] = "Approved for incident window INC-4921.",
                ["ActionUrl"] = "https://querygate.acme.com/access",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.AccessRequestRejected,
            category: "Access & Scripts",
            name: "Access Request Rejected",
            description: "Sent to the requester when an administrator rejects a database access request.",
            badgeText: "REJECTED",
            badgeTone: "bad",
            subject: "[Query Gate] Access request rejected for {{DatabaseName}}",
            preheader: "Your access request for {{DatabaseName}} was rejected.",
            headline: "Database access request rejected",
            body: """
                Your database access request in **{{WorkspaceName}}** was rejected by **{{ReviewerName}}**.

                [details]
                Database: {{DatabaseName}} ({{Environment}})
                Permissions: {{Permissions}}
                Object Scope: {{Scope}}
                Reviewed By: {{ReviewerName}}
                [/details]

                **Reviewer Reason**
                [code]{{Comment}}[/code]

                If you still need access, review the feedback above and submit a new request with updated scope or justification.
                """,
            ctaLabel: "View My Access",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Contact your workspace administrator if you need clarification on access policy.",
            vars:
            [
                new("DatabaseName", "Target database name"),
                new("Environment", "Database environment"),
                new("Permissions", "Requested permission codes"),
                new("Scope", "Object scope"),
                new("ReviewerName", "Administrator who rejected"),
                new("Comment", "Rejection reason"),
                new("ActionUrl", "Link to My Access")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["DatabaseName"] = "OrdersDB",
                ["Environment"] = "Production",
                ["Permissions"] = "UPDATE, DELETE",
                ["Scope"] = "All objects",
                ["ReviewerName"] = "admin@acme.com",
                ["Comment"] = "Please submit a Script Request for production data modifications instead of standing write access.",
                ["ActionUrl"] = "https://querygate.acme.com/access",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.ScriptRequestSubmitted,
            category: "Access & Scripts",
            name: "New Script Request Submitted",
            description: "Sent to workspace administrators when a user submits a SQL script for review.",
            badgeText: "SCRIPT REVIEW",
            badgeTone: "info",
            subject: "[Query Gate] Script review requested: {{ScriptTitle}}",
            preheader: "{{RequesterName}} submitted '{{ScriptTitle}}' for approval.",
            headline: "New SQL script pending review",
            body: """
                **{{RequesterName}}** submitted a SQL script for review on **{{DatabaseName}}** in **{{WorkspaceName}}**.

                [details]
                Script Title: {{ScriptTitle}}
                Requester: {{RequesterName}}
                Database: {{DatabaseName}} ({{Environment}})
                [/details]

                **Justification**
                [code]{{Justification}}[/code]

                Inspect the script in the Approvals queue before authorizing execution.
                """,
            ctaLabel: "Inspect script request",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Administrators can approve as-is, modify the script before approval, or enable auto-run.",
            vars:
            [
                new("RequesterName", "Script author"),
                new("ScriptTitle", "Script title"),
                new("DatabaseName", "Target database name"),
                new("Environment", "Database environment"),
                new("Justification", "Submission justification"),
                new("ActionUrl", "Link to Approvals page")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["RequesterName"] = "alice.morgan@acme.com",
                ["ScriptTitle"] = "Backfill missing invoice region codes",
                ["DatabaseName"] = "BillingDB",
                ["Environment"] = "Production",
                ["Justification"] = "Backfills null RegionCode values for EU orders created on Dec 5.",
                ["ActionUrl"] = "https://querygate.acme.com/admin/approvals",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.ScriptRequestApproved,
            category: "Access & Scripts",
            name: "Script Request Approved",
            description: "Sent to the requester when an administrator approves their SQL script request.",
            badgeText: "APPROVED",
            badgeTone: "ok",
            subject: "[Query Gate] Script approved: {{ScriptTitle}}",
            preheader: "Your script '{{ScriptTitle}}' was approved.",
            headline: "SQL script approved",
            body: """
                Your script request **{{ScriptTitle}}** in **{{WorkspaceName}}** was approved by **{{ReviewerName}}**.

                [details]
                Script Title: {{ScriptTitle}}
                Database: {{DatabaseName}} ({{Environment}})
                Execution Mode: {{ExecutionMode}}
                Reviewer Comment: {{Comment}}
                [/details]

                Visit Script Requests to view status or run the approved script.
                """,
            ctaLabel: "Open Script Requests",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Approved scripts run once and are linked to their audit record.",
            vars:
            [
                new("ScriptTitle", "Script title"),
                new("DatabaseName", "Target database name"),
                new("Environment", "Database environment"),
                new("ExecutionMode", "Auto-run on approval or Manual run"),
                new("ReviewerName", "Approving administrator"),
                new("Comment", "Reviewer comment"),
                new("ActionUrl", "Link to Script Requests")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["ScriptTitle"] = "Backfill missing invoice region codes",
                ["DatabaseName"] = "BillingDB",
                ["Environment"] = "Production",
                ["ExecutionMode"] = "Manual execution enabled",
                ["ReviewerName"] = "admin@acme.com",
                ["Comment"] = "LGTM. Verified row filter.",
                ["ActionUrl"] = "https://querygate.acme.com/scripts",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.ScriptRequestRejected,
            category: "Access & Scripts",
            name: "Script Request Rejected",
            description: "Sent to the requester when an administrator rejects their SQL script request.",
            badgeText: "REJECTED",
            badgeTone: "bad",
            subject: "[Query Gate] Script rejected: {{ScriptTitle}}",
            preheader: "Your script '{{ScriptTitle}}' was rejected.",
            headline: "SQL script request rejected",
            body: """
                Your script request **{{ScriptTitle}}** in **{{WorkspaceName}}** was rejected by **{{ReviewerName}}**.

                [details]
                Script Title: {{ScriptTitle}}
                Database: {{DatabaseName}} ({{Environment}})
                Reviewed By: {{ReviewerName}}
                [/details]

                **Reviewer Reason**
                [code]{{Comment}}[/code]
                """,
            ctaLabel: "View Script Requests",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Adjust the script based on reviewer feedback and resubmit when ready.",
            vars:
            [
                new("ScriptTitle", "Script title"),
                new("DatabaseName", "Target database name"),
                new("Environment", "Database environment"),
                new("ReviewerName", "Reviewing administrator"),
                new("Comment", "Rejection reason"),
                new("ActionUrl", "Link to Script Requests")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["ScriptTitle"] = "Purge staging audit rows",
                ["DatabaseName"] = "BillingDB",
                ["Environment"] = "Production",
                ["ReviewerName"] = "admin@acme.com",
                ["Comment"] = "Missing WHERE clause date bound on DELETE statement.",
                ["ActionUrl"] = "https://querygate.acme.com/scripts",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.ScriptExecuted,
            category: "Access & Scripts",
            name: "Approved Script Executed",
            description: "Sent to the script requester when an approved script finishes executing successfully.",
            badgeText: "EXECUTED",
            badgeTone: "ok",
            subject: "[Query Gate] Script executed: {{ScriptTitle}}",
            preheader: "{{ScriptTitle}} completed on {{DatabaseName}}.",
            headline: "Approved script completed",
            body: """
                Your approved script **{{ScriptTitle}}** finished running on **{{DatabaseName}}** in **{{WorkspaceName}}**.

                [details]
                Script Title: {{ScriptTitle}}
                Database: {{DatabaseName}}
                Executed By: {{Executor}}
                Completed At (UTC): {{TimestampUtc}}
                [/details]

                **Execution Summary**
                [code]{{ResultSummary}}[/code]
                """,
            ctaLabel: "View execution summary",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Full audit details are available in the workspace Audit Logs.",
            vars:
            [
                new("ScriptTitle", "Script title"),
                new("DatabaseName", "Target database name"),
                new("Executor", "User or System who ran the script"),
                new("ResultSummary", "Rows affected and returned summary"),
                new("ActionUrl", "Link to Script Requests")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["ScriptTitle"] = "Backfill missing invoice region codes",
                ["DatabaseName"] = "BillingDB",
                ["Executor"] = "System",
                ["ResultSummary"] = "Success. 42 rows affected, 0 returned.",
                ["ActionUrl"] = "https://querygate.acme.com/scripts",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.ScriptFailed,
            category: "Access & Scripts",
            name: "Approved Script Failed",
            description: "Sent to the script requester when execution of an approved script fails or is denied.",
            badgeText: "FAILED",
            badgeTone: "bad",
            subject: "[Query Gate] Script failed: {{ScriptTitle}}",
            preheader: "Execution of '{{ScriptTitle}}' failed on {{DatabaseName}}.",
            headline: "Approved script failed",
            body: """
                Execution of your approved script **{{ScriptTitle}}** failed on **{{DatabaseName}}** in **{{WorkspaceName}}**.

                [details]
                Script Title: {{ScriptTitle}}
                Database: {{DatabaseName}}
                Executor: {{Executor}}
                Attempted At (UTC): {{TimestampUtc}}
                [/details]

                **Error Summary**
                [code]{{ResultSummary}}[/code]

                Review the error details and submit an updated script request if needed.
                """,
            ctaLabel: "Open Script Requests",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Failed executions are logged in the workspace audit trail.",
            vars:
            [
                new("ScriptTitle", "Script title"),
                new("DatabaseName", "Target database name"),
                new("Executor", "User or System"),
                new("ResultSummary", "Failure reason and error message"),
                new("ActionUrl", "Link to Script Requests")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["ScriptTitle"] = "Backfill missing invoice region codes",
                ["DatabaseName"] = "BillingDB",
                ["Executor"] = "System",
                ["ResultSummary"] = "Timeout: Query exceeded the 300s execution limit.",
                ["ActionUrl"] = "https://querygate.acme.com/scripts",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.AccessExpiringSoon,
            category: "Access & Scripts",
            name: "Permission Grants Expiring Soon",
            description: "Reminder sent to users when time-bound database permissions are nearing expiration.",
            badgeText: "EXPIRING SOON",
            badgeTone: "warn",
            subject: "[Query Gate] {{GrantCount}} database grant(s) expiring soon",
            preheader: "Your temporary database access expires by {{EarliestExpiry}}.",
            headline: "Your database access is expiring soon",
            body: """
                One or more of your time-bound database permissions in **{{WorkspaceName}}** will expire soon.

                [details]
                Expiring Grants: {{GrantCount}}
                Earliest Expiration (UTC): {{EarliestExpiry}}
                [/details]

                If you still require access for ongoing work, request an extension before the expiration window closes.
                """,
            ctaLabel: "Request extension",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Expired grants are purged automatically after the grace period.",
            vars:
            [
                new("GrantCount", "Number of expiring grants"),
                new("EarliestExpiry", "Earliest grant expiration UTC time"),
                new("ActionUrl", "Link to My Access")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["GrantCount"] = "2",
                ["EarliestExpiry"] = "2026-12-07 09:00:00Z",
                ["ActionUrl"] = "https://querygate.acme.com/access",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.AccessRequestExpired,
            category: "Access & Scripts",
            name: "Pending Access Request Auto-Expired",
            description: "Sent to the requester when a pending access request expires after 14 days without review.",
            badgeText: "EXPIRED",
            badgeTone: "warn",
            subject: "[Query Gate] Access request expired for {{DatabaseName}}",
            preheader: "Your pending request on {{DatabaseName}} expired after 14 days.",
            headline: "Pending access request expired",
            body: """
                Your pending access request on **{{DatabaseName}}** in **{{WorkspaceName}}** was automatically marked as **Expired** because it remained unreviewed for 14 days.

                [details]
                Database: {{DatabaseName}}
                Requested Permissions: {{Permissions}}
                Object Scope: {{Scope}}
                Submitted At (UTC): {{SubmittedAt}}
                [/details]

                If you still require this access, submit a fresh request and alert your workspace administrator.
                """,
            ctaLabel: "Submit new request",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Automatic request expiration keeps pending approval queues clean and secure.",
            vars:
            [
                new("DatabaseName", "Target database name"),
                new("Permissions", "Requested permissions"),
                new("Scope", "Object scope"),
                new("SubmittedAt", "Original submission timestamp"),
                new("ActionUrl", "Link to My Access")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["DatabaseName"] = "OrdersDB",
                ["Permissions"] = "SELECT",
                ["Scope"] = "All objects",
                ["SubmittedAt"] = "2026-11-22 11:30:00Z",
                ["ActionUrl"] = "https://querygate.acme.com/access",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        // --- 3. Direct Access & Lifecycle ---
        Def(
            key: EmailTemplateKeys.DirectAccessChanged,
            category: "Direct Access & Lifecycle",
            name: "Direct Database Access Changed",
            description: "Sent to a user when an administrator directly grants, updates, or revokes permissions on a database.",
            badgeText: "ACCESS UPDATED",
            badgeTone: "info",
            subject: "[Query Gate] Permissions updated on {{DatabaseName}}",
            preheader: "{{ActorEmail}} updated your permissions on {{DatabaseName}}.",
            headline: "Your database permissions were updated",
            body: """
                An administrator (**{{ActorEmail}}**) updated your direct access grants on **{{DatabaseName}}** in **{{WorkspaceName}}**.

                [details]
                Database: {{DatabaseName}} ({{Environment}})
                Effect: {{Effect}}
                Permissions: {{Permissions}}
                Object Scopes: {{Scopes}}
                Expires At (UTC): {{ExpiresAt}}
                Change Summary: {{ChangeSummary}}
                [/details]

                Review your active permissions in My Access or open the Query Workspace.
                """,
            ctaLabel: "View My Access",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Direct grant modifications take effect immediately.",
            vars:
            [
                new("ActorEmail", "Administrator who made the change"),
                new("DatabaseName", "Target database name"),
                new("Environment", "Database environment"),
                new("Effect", "Allow or Deny"),
                new("Permissions", "Active permission codes"),
                new("Scopes", "Configured object scopes"),
                new("ExpiresAt", "Optional expiration timestamp"),
                new("ChangeSummary", "Summary of added/updated/removed rules"),
                new("ActionUrl", "Link to My Access")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["ActorEmail"] = "admin@acme.com",
                ["DatabaseName"] = "AnalyticsDB",
                ["Environment"] = "QA",
                ["Effect"] = "Allow",
                ["Permissions"] = "SELECT, VIEW DEFINITION, EXPORT",
                ["Scopes"] = "reporting.*",
                ["ExpiresAt"] = "Never",
                ["ChangeSummary"] = "+2 added, ~0 updated, -0 removed",
                ["ActionUrl"] = "https://querygate.acme.com/access",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.WorkspaceMembershipChanged,
            category: "Direct Access & Lifecycle",
            name: "Workspace Membership or Role Changed",
            description: "Sent when an existing user is added to a workspace, has their workspace role updated, or is promoted to SuperAdmin.",
            badgeText: "ROLE UPDATED",
            badgeTone: "brand",
            subject: "[Query Gate] Your access to {{WorkspaceName}} was updated",
            preheader: "Your role in {{WorkspaceName}} is now {{AssignedRole}}.",
            headline: "Workspace membership and role update",
            body: """
                Hello {{UserDisplayName}},

                An administrator (**{{ActorEmail}}**) updated your workspace membership in **{{WorkspaceName}}**.

                [details]
                Workspace: {{WorkspaceName}}
                Change Type: {{ChangeSummary}}
                Current Role: {{AssignedRole}}
                Updated At (UTC): {{TimestampUtc}}
                [/details]

                You can switch workspaces anytime using the workspace selector in the Query Gate topbar.
                """,
            ctaLabel: "Open Query Gate",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "If you already have an active session, sign out and back in if role claims need refreshing.",
            vars:
            [
                new("UserDisplayName", "Recipient display name"),
                new("ActorEmail", "Administrator who performed the update"),
                new("AssignedRole", "New workspace or platform role"),
                new("ChangeSummary", "Added to workspace, Role changed, or Promoted to SuperAdmin"),
                new("ActionUrl", "Link to workspace dashboard")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Finance",
                ["UserDisplayName"] = "Alice Morgan",
                ["ActorEmail"] = "admin@acme.com",
                ["AssignedRole"] = "Developer",
                ["ChangeSummary"] = "Added to workspace",
                ["ActionUrl"] = "https://querygate.acme.com/t/acme-finance/dashboard",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.AccountStatusChanged,
            category: "Direct Access & Lifecycle",
            name: "Account Status Changed",
            description: "Sent to a user when their account is activated, deactivated, or SuperAdmin privileges are revoked.",
            badgeText: "ACCOUNT STATUS",
            badgeTone: "warn",
            subject: "[Query Gate] Your account status is now {{NewStatus}}",
            preheader: "Account status updated by {{ActorEmail}}: {{NewStatus}}.",
            headline: "Your account status changed",
            body: """
                Hello {{UserDisplayName}},

                An administrator (**{{ActorEmail}}**) updated your Query Gate account status.

                [details]
                Account: {{UserEmail}}
                New Status: {{NewStatus}}
                Details: {{ChangeDetails}}
                Changed At (UTC): {{TimestampUtc}}
                [/details]

                If you have questions about this change, reach out to your administrator.
                """,
            ctaLabel: "Open Query Gate",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Deactivating an account immediately revokes active browser sessions and cancels running queries.",
            vars:
            [
                new("UserDisplayName", "Recipient display name"),
                new("UserEmail", "Recipient email"),
                new("NewStatus", "Activated, Deactivated, or SuperAdmin Revoked"),
                new("ChangeDetails", "Context about the status change"),
                new("ActorEmail", "Administrator who made the change"),
                new("ActionUrl", "Link to Query Gate")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["UserDisplayName"] = "Alice Morgan",
                ["UserEmail"] = "alice.morgan@acme.com",
                ["NewStatus"] = "Deactivated",
                ["ChangeDetails"] = "Active browser sessions and refresh tokens were revoked.",
                ["ActorEmail"] = "admin@acme.com",
                ["ActionUrl"] = "https://querygate.acme.com/Account/Login",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.AccountExpiringSoon,
            category: "Direct Access & Lifecycle",
            name: "Account Expiration Warning",
            description: "Reminder sent to users before their Query Gate user account ExpiresAt date arrives.",
            badgeText: "ACCOUNT EXPIRING",
            badgeTone: "warn",
            subject: "[Query Gate] Your account expires on {{ExpiresAt}}",
            preheader: "Your Query Gate account access will expire soon.",
            headline: "Your Query Gate account is expiring soon",
            body: """
                Hello {{UserDisplayName}},

                Your Query Gate account (**{{UserEmail}}**) has a scheduled expiration date approaching.

                [details]
                Account: {{UserEmail}}
                Expires At (UTC): {{ExpiresAt}}
                [/details]

                Once expired, you will no longer be able to sign in or execute queries. Contact your administrator if your access needs to be extended.
                """,
            ctaLabel: "Open Query Gate",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Temporary account expirations help enforce least-privilege access for time-bound engagements.",
            vars:
            [
                new("UserDisplayName", "User display name"),
                new("UserEmail", "User email"),
                new("ExpiresAt", "Account expiration UTC timestamp"),
                new("ActionUrl", "Link to Query Gate")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Platform",
                ["UserDisplayName"] = "Contractor One",
                ["UserEmail"] = "contractor@partner.com",
                ["ExpiresAt"] = "2026-12-07 18:00:00Z",
                ["ActionUrl"] = "https://querygate.acme.com/Account/Login",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        // --- 4. Security & Auth ---
        Def(
            key: EmailTemplateKeys.PasswordChanged,
            category: "Security & Auth",
            name: "Password Changed Confirmation",
            description: "Security confirmation sent to a user when they change or set their own password via UI or API.",
            badgeText: "SECURITY NOTICE",
            badgeTone: "ok",
            subject: "[Query Gate] Your password was changed",
            preheader: "Security confirmation: your Query Gate password was updated.",
            headline: "Your password has been updated",
            body: """
                Hello {{UserDisplayName}},

                This is a confirmation that the password for your Query Gate account (**{{UserEmail}}**) was changed.

                [details]
                Account: {{UserEmail}}
                Method: {{ChangeMethod}}
                Client IP: {{ClientIp}}
                Changed At (UTC): {{TimestampUtc}}
                [/details]

                If you made this change, no further action is needed. If you did not authorize this change, contact your administrator immediately.
                """,
            ctaLabel: "Review account security",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Automated security notice from Query Gate authentication.",
            vars:
            [
                new("UserDisplayName", "User display name"),
                new("UserEmail", "User email"),
                new("ChangeMethod", "Web UI or REST API"),
                new("ClientIp", "Source IP address if available"),
                new("ActionUrl", "Link to Account Manage page")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Platform",
                ["UserDisplayName"] = "Alice Morgan",
                ["UserEmail"] = "alice.morgan@acme.com",
                ["ChangeMethod"] = "Web Account Settings",
                ["ClientIp"] = "203.0.113.42",
                ["ActionUrl"] = "https://querygate.acme.com/Account/Manage",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.AccountLockoutAlert,
            category: "Security & Auth",
            name: "Account Lockout Alert",
            description: "Sent to the affected user and administrators when an account is locked after repeated failed sign-in attempts.",
            badgeText: "LOCKOUT ALERT",
            badgeTone: "bad",
            subject: "[Query Gate] Security alert: account locked ({{TargetEmail}})",
            preheader: "Repeated failed sign-in attempts locked {{TargetEmail}}.",
            headline: "Account locked after failed sign-in attempts",
            body: """
                A Query Gate account has been temporarily locked due to repeated failed sign-in attempts.

                [details]
                Account: {{TargetEmail}}
                Client IP: {{ClientIp}}
                Lockout Reason: {{Reason}}
                Locked At (UTC): {{TimestampUtc}}
                [/details]

                If you recognize this activity, wait for the 15-minute lockout window to clear or contact an administrator to reset your password. If this was unexpected, alert your security team.
                """,
            ctaLabel: "Inspect Users & Audit Logs",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Accounts lock automatically after 5 consecutive invalid sign-in attempts.",
            vars:
            [
                new("TargetEmail", "Email of the locked account"),
                new("ClientIp", "Source IP address of the attempt"),
                new("Reason", "Password or Passkey lockout detail"),
                new("ActionUrl", "Link to Audit Logs or Login")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["TargetEmail"] = "alice.morgan@acme.com",
                ["ClientIp"] = "198.51.100.14",
                ["Reason"] = "5 consecutive failed password attempts (15 minute lockout).",
                ["ActionUrl"] = "https://querygate.acme.com/admin/audit",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.SecurityQueryDenied,
            category: "Security & Auth",
            name: "SQL Gate Hard Denial Alert",
            description: "Throttled alert sent to workspace administrators when SQL Gate blocks a high-risk or disallowed statement.",
            badgeText: "SECURITY BLOCK",
            badgeTone: "bad",
            subject: "[Query Gate] Blocked high-risk SQL on {{DatabaseName}} ({{Environment}})",
            preheader: "SQL Gate blocked a statement by {{ActorEmail}} on {{DatabaseName}}.",
            headline: "High-risk SQL blocked by SQL Gate",
            body: """
                Query Gate's SQL Gate rejected a disallowed or unparseable statement in **{{WorkspaceName}}**.

                [details]
                User: {{ActorEmail}}
                Database: {{DatabaseName}} ({{Environment}})
                Denial Reason: {{DenialReason}}
                Client IP: {{ClientIp}}
                Timestamp (UTC): {{TimestampUtc}}
                [/details]

                **Blocked SQL Preview**
                [code]{{SqlPreview}}[/code]
                """,
            ctaLabel: "Inspect Audit Logs",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Similar denials from the same user and database are throttled during a short cooldown window.",
            vars:
            [
                new("ActorEmail", "User who submitted the query"),
                new("DatabaseName", "Target database name"),
                new("Environment", "Database environment"),
                new("DenialReason", "SQL Gate denial reason"),
                new("SqlPreview", "Truncated SQL snippet"),
                new("ClientIp", "Source IP address"),
                new("ActionUrl", "Link to Audit Logs")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["ActorEmail"] = "alice.morgan@acme.com",
                ["DatabaseName"] = "OrdersDB",
                ["Environment"] = "Production",
                ["DenialReason"] = "System procedure execution (xp_cmdshell) is prohibited by SQL Gate.",
                ["SqlPreview"] = "EXEC xp_cmdshell 'whoami';",
                ["ClientIp"] = "203.0.113.42",
                ["ActionUrl"] = "https://querygate.acme.com/admin/audit",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.ProductionWriteExecuted,
            category: "Security & Auth",
            name: "Production Write / DDL Executed",
            description: "Throttled alert sent to workspace administrators when a write or DDL operation succeeds on a Production database.",
            badgeText: "PROD CHANGE",
            badgeTone: "warn",
            subject: "[Query Gate] Production write on {{DatabaseName}} by {{ActorEmail}}",
            preheader: "{{StatementTypes}} executed on {{DatabaseName}} ({{RowsAffected}} rows affected).",
            headline: "Write or DDL executed on Production",
            body: """
                A mutating SQL statement completed successfully on a **Production** database in **{{WorkspaceName}}**.

                [details]
                User: {{ActorEmail}}
                Database: {{DatabaseName}} ({{Environment}})
                Statements: {{StatementTypes}}
                Rows Affected: {{RowsAffected}}
                Duration: {{DurationMs}} ms
                Timestamp (UTC): {{TimestampUtc}}
                [/details]

                **SQL Preview**
                [code]{{SqlPreview}}[/code]
                """,
            ctaLabel: "Review Audit Trail",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Repeated production writes by the same user on the same database are rate-limited to avoid inbox noise.",
            vars:
            [
                new("ActorEmail", "User who executed the statement"),
                new("DatabaseName", "Production database name"),
                new("Environment", "Database environment"),
                new("StatementTypes", "Statement types executed"),
                new("RowsAffected", "Total rows affected"),
                new("DurationMs", "Execution duration in ms"),
                new("SqlPreview", "Truncated SQL snippet"),
                new("ActionUrl", "Link to Audit Logs")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["ActorEmail"] = "alice.morgan@acme.com",
                ["DatabaseName"] = "OrdersDB",
                ["Environment"] = "Production",
                ["StatementTypes"] = "UPDATE",
                ["RowsAffected"] = "3",
                ["DurationMs"] = "48",
                ["SqlPreview"] = "UPDATE dbo.Orders SET Status = 'Verified' WHERE Id IN (1042, 1043, 1044);",
                ["ActionUrl"] = "https://querygate.acme.com/admin/audit",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        // --- 5. Monitoring & Platform ---
        Def(
            key: EmailTemplateKeys.DatabaseOffline,
            category: "Monitoring & Platform",
            name: "Database Health Offline Alert",
            description: "Sent to workspace administrators and SuperAdmins when a monitored database fails its connectivity check.",
            badgeText: "OFFLINE",
            badgeTone: "bad",
            subject: "[Query Gate] Database offline: {{DatabaseName}} ({{Environment}})",
            preheader: "Health check failed for {{DatabaseName}} in {{WorkspaceName}}.",
            headline: "Monitored database went offline",
            body: """
                Query Gate health monitoring detected that **{{DatabaseName}}** is unreachable in **{{WorkspaceName}}**.

                [details]
                Database: {{DatabaseName}}
                Environment: {{Environment}}
                Engine: {{Engine}}
                Detected At (UTC): {{TimestampUtc}}
                [/details]

                **Connection Error**
                [code]{{ErrorMessage}}[/code]

                Check network reachability, credentials, and target database availability.
                """,
            ctaLabel: "Open Databases & Health",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "You will receive a recovery notification automatically once the database comes back online.",
            vars:
            [
                new("DatabaseName", "Database name"),
                new("Environment", "Database environment"),
                new("Engine", "Database engine"),
                new("ErrorMessage", "Health probe error message"),
                new("ActionUrl", "Link to Databases page")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["DatabaseName"] = "OrdersDB",
                ["Environment"] = "Production",
                ["Engine"] = "PostgreSQL",
                ["ErrorMessage"] = "Connection timed out after 5000ms (tcp://db-orders.internal:5432).",
                ["ActionUrl"] = "https://querygate.acme.com/admin/databases",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.DatabaseOnline,
            category: "Monitoring & Platform",
            name: "Database Health Recovery Alert",
            description: "Sent to workspace administrators and SuperAdmins when an offline database recovers and passes health checks.",
            badgeText: "RECOVERED",
            badgeTone: "ok",
            subject: "[Query Gate] Database back online: {{DatabaseName}} ({{Environment}})",
            preheader: "{{DatabaseName}} is reachable again ({{LatencyMs}} ms).",
            headline: "Database connectivity restored",
            body: """
                **{{DatabaseName}}** in **{{WorkspaceName}}** is reachable again and passed its health check.

                [details]
                Database: {{DatabaseName}}
                Environment: {{Environment}}
                Engine: {{Engine}}
                Probe Latency: {{LatencyMs}} ms
                Recovered At (UTC): {{TimestampUtc}}
                [/details]
                """,
            ctaLabel: "View Databases",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Automated health monitoring recovery notice from Query Gate.",
            vars:
            [
                new("DatabaseName", "Database name"),
                new("Environment", "Database environment"),
                new("Engine", "Database engine"),
                new("LatencyMs", "Health probe round-trip latency in ms"),
                new("ActionUrl", "Link to Databases page")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Production",
                ["DatabaseName"] = "OrdersDB",
                ["Environment"] = "Production",
                ["Engine"] = "PostgreSQL",
                ["LatencyMs"] = "18",
                ["ActionUrl"] = "https://querygate.acme.com/admin/databases",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.WorkspaceLifecycleAlert,
            category: "Monitoring & Platform",
            name: "Workspace Lifecycle & Quota Alert",
            description: "Sent to workspace contact email or administrators when a workspace is created, toggled, or reaches user/database quotas.",
            badgeText: "WORKSPACE EVENT",
            badgeTone: "info",
            subject: "[Query Gate] {{EventTitle}} ({{WorkspaceName}})",
            preheader: "{{EventSummary}}",
            headline: "{{EventTitle}}",
            body: """
                A platform governance update occurred for workspace **{{WorkspaceName}}**.

                [details]
                Workspace: {{WorkspaceName}} (/t/{{WorkspaceSlug}})
                Event: {{EventTitle}}
                Actor: {{ActorEmail}}
                Details: {{EventSummary}}
                Timestamp (UTC): {{TimestampUtc}}
                [/details]
                """,
            ctaLabel: "Open Workspace",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "Sent to workspace administrators and registered workspace contact email.",
            vars:
            [
                new("WorkspaceSlug", "Workspace URL slug"),
                new("EventTitle", "Lifecycle or quota event title"),
                new("EventSummary", "Summary of the change or quota threshold"),
                new("ActorEmail", "SuperAdmin or Admin who triggered the event"),
                new("ActionUrl", "Link to workspace or platform tenants")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Acme Finance",
                ["WorkspaceSlug"] = "acme-finance",
                ["EventTitle"] = "User Quota Reached (10 / 10)",
                ["EventSummary"] = "Workspace has reached 100% of its configured Max Users quota (10 of 10).",
                ["ActorEmail"] = "superadmin@acme.com",
                ["ActionUrl"] = "https://querygate.acme.com/platform/tenants",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            }),

        Def(
            key: EmailTemplateKeys.TestEmail,
            category: "Monitoring & Platform",
            name: "SMTP & Template Test Email",
            description: "Sent when verifying SMTP delivery in Settings or testing a template from the Email Templates studio.",
            badgeText: "SMTP VERIFIED",
            badgeTone: "brand",
            subject: "[Query Gate] Test notification",
            preheader: "Your Query Gate outbound SMTP configuration is working properly.",
            headline: "Query Gate email delivery test",
            body: """
                This is a test notification from **Query Gate** confirming that your outbound SMTP transport and branded email templates are configured correctly.

                [details]
                Workspace / Scope: {{WorkspaceName}}
                SMTP Host: {{SmtpHost}}
                SSL / TLS Enabled: {{EnableSsl}}
                Sender: {{SenderLabel}}
                Sent At (UTC): {{TimestampUtc}}
                [/details]
                """,
            ctaLabel: "Open Query Gate",
            ctaUrl: "{{ActionUrl}}",
            footerNote: "You received this test message because an administrator triggered an SMTP delivery check.",
            vars:
            [
                new("SmtpHost", "Configured SMTP host and port"),
                new("EnableSsl", "Whether SSL/TLS is enabled"),
                new("SenderLabel", "Configured sender display name and email"),
                new("ActionUrl", "Link to Query Gate")
            ],
            sample: new Dictionary<string, string>
            {
                ["WorkspaceName"] = "Platform",
                ["SmtpHost"] = "smtp.office365.com:587",
                ["EnableSsl"] = "True",
                ["SenderLabel"] = "Query Gate Notifications <noreply@acme.com>",
                ["ActionUrl"] = "https://querygate.acme.com/platform/settings?tab=templates",
                ["AppUrl"] = "https://querygate.acme.com",
                ["TimestampUtc"] = "2026-12-06 11:30:00Z"
            })
    ];

    private static EmailTemplateDefinition Def(
        string key,
        string category,
        string name,
        string description,
        string badgeText,
        string badgeTone,
        string subject,
        string preheader,
        string headline,
        string body,
        string ctaLabel,
        string ctaUrl,
        string footerNote,
        EmailTokenInfo[] vars,
        Dictionary<string, string> sample)
    {
        var allVars = vars.Concat(CommonTokens).ToArray();
        var entity = new EmailTemplate
        {
            TemplateKey = key,
            Category = category,
            DisplayName = name,
            Description = description,
            IsEnabled = true,
            UseCustomHtml = false,
            SubjectTemplate = subject,
            PreheaderTemplate = preheader,
            BadgeText = badgeText,
            BadgeTone = badgeTone,
            HeadlineTemplate = headline,
            BodyTemplate = body.Replace("\r\n", "\n").Trim(),
            CtaLabel = ctaLabel,
            CtaUrlTemplate = ctaUrl,
            FooterNote = footerNote
        };
        return new EmailTemplateDefinition(entity, allVars, sample);
    }
}
