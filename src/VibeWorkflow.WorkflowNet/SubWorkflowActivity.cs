using System;
using System.Linq;
using System.Threading.Tasks;
using VibeWorkflow.PetriNet;

namespace VibeWorkflow.WorkflowNet;

/// <summary>
/// An activity that runs a complete child workflow synchronously and returns its output token data.
/// The parent's incoming token data is passed as initial data to the child workflow,
/// and the child's sink-place token data is returned as this activity's output.
/// </summary>
public class SubWorkflowActivity : Activity
{
    private readonly WorkflowNet _childWorkflow;
    private readonly WorkflowEngine _engine;

    public SubWorkflowActivity(WorkflowNet childWorkflow, WorkflowEngine engine)
    {
        _childWorkflow = childWorkflow ?? throw new ArgumentNullException(nameof(childWorkflow));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        Id = childWorkflow.Name ?? "SubWorkflow";
    }

    public override string? DisplayName => _childWorkflow.Name;

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, $"Starting sub-workflow: {_childWorkflow.Name}");

        var childInstance = _engine.CreateInstance(_childWorkflow, initialData: incomingToken.Data);
        await _engine.ExecuteToCompletion(childInstance);

        // Any non-Completed terminal state (Failed, Compensated, CompensationFailed) means the
        // child did not succeed. Surface it so the parent's own abort/recovery kicks in.
        if (childInstance.Status != WorkflowInstanceStatus.Completed)
            throw new InvalidOperationException(
                $"Sub-workflow '{_childWorkflow.Name}' failed: {childInstance.Error?.Message}",
                childInstance.Error);

        var sinkPlace = childInstance.Workflow.SinkPlace;
        var sinkToken = sinkPlace != null
            ? childInstance.Marking.TokensAt(sinkPlace).FirstOrDefault()
            : null;
        if (sinkToken != null)
        {
            var result = new TokenData();
            foreach (var key in sinkToken.Data.Keys)
                result.SetValue(key, sinkToken.Data.GetValue<object>(key));
            Log(context, $"Sub-workflow completed: {_childWorkflow.Name}");
            return result;
        }

        Log(context, $"Sub-workflow completed with no output token: {_childWorkflow.Name}");
        return CopyData(incomingToken);
    }
}
