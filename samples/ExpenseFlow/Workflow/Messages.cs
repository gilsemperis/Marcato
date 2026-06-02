namespace ExpenseFlow.Workflow;

/// <summary>
/// Wire-level message-type and topic constants shared by the workflow host and the CLI roles.
/// One place keeps producer + consumer in sync — a renamed topic here breaks both sides at
/// compile time instead of silently going to /dev/null.
/// </summary>
public static class Messages
{
    /// <summary>Kafka bootstrap topics. Initiator + outbound (host emits) + resume (host consumes).</summary>
    public static class Topics
    {
        // Initiator: employee CLI publishes; host's initiator consumer creates a new workflow instance.
        public const string Submitted = "expense.submitted";

        // Outbound: host publishes, role CLIs consume to render prompts/notifications.
        public const string ManagerReviewNeeded = "expense.manager-review-needed";
        public const string Escalation          = "expense.escalation";
        public const string FinanceHandoff      = "expense.finance-handoff";
        public const string Completed           = "expense.completed";

        // Resume: role CLIs publish; KafkaInboxBridge dispatches to engine.Resume.
        public const string ManagerDecision = "expense.manager-decision";
    }

    /// <summary>
    /// Logical message types passed to <c>engine.Resume</c>. The workflow's <c>MessageActivity</c>
    /// listens on these strings, not on Kafka topic names — so a topic rename doesn't touch the
    /// workflow definition.
    /// </summary>
    public static class MessageTypes
    {
        public const string ManagerDecision = "manager-decision";
    }

    /// <summary>
    /// Token-data field names. These are the variables that flow on the token; activities read
    /// and write them, decision guards reference them. Centralized so a rename surfaces at compile
    /// time rather than as a silent guard-evaluates-false.
    /// </summary>
    public static class Fields
    {
        public const string InstanceId    = "instanceId";
        public const string EmployeeId    = "employeeId";
        public const string Amount        = "amount";
        public const string Category      = "category";
        public const string Description   = "description";
        public const string Decision      = "decision";   // approve | reject  (populated on Resume)
        public const string Comment       = "comment";    // optional manager note (populated on Resume)
        public const string Outcome       = "outcome";    // approved | rejected | escalated
    }

    /// <summary>Values the <see cref="Fields.Decision"/> field can take from a manager response.</summary>
    public static class Decisions
    {
        public const string Approve = "approve";
        public const string Reject  = "reject";
    }

    /// <summary>Values the <see cref="Fields.Outcome"/> field can take in the final notification.</summary>
    public static class Outcomes
    {
        public const string Approved  = "approved";
        public const string Rejected  = "rejected";
        public const string Escalated = "escalated";
    }

    /// <summary>Dollar threshold above which a manager review is required.</summary>
    public const decimal ManagerReviewThreshold = 500m;

    /// <summary>
    /// How long the workflow waits on a manager decision before escalating to VP. Defaults to 60
    /// seconds so the timeout branch is observable during a demo; set
    /// <c>EXPENSEFLOW_MANAGER_TIMEOUT_SECONDS</c> in production to the real SLA (typically 48h).
    /// Resolved once at process startup (when the workflow definition is built).
    /// </summary>
    public static readonly System.TimeSpan ManagerReviewTimeout = System.TimeSpan.FromSeconds(
        int.TryParse(System.Environment.GetEnvironmentVariable("EXPENSEFLOW_MANAGER_TIMEOUT_SECONDS"), out var s) && s > 0
            ? s
            : 60);
}
