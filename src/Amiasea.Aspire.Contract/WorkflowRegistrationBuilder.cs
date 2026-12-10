namespace Amiasea.Aspire.Contract;

public sealed class WorkflowRegistrationBuilder
{
    private readonly WorkflowEngine.WorkflowRegistration _registration;

    internal WorkflowRegistrationBuilder(WorkflowEngine.WorkflowRegistration registration)
    {
        _registration = registration;
    }

    public WorkflowRegistrationBuilder WaitForWorkflow<TUpstream>(object? serviceKey = null)
        where TUpstream : WorkflowResource
    {
        _registration.Dependencies.Add(new WorkflowEngine.WorkflowKey(typeof(TUpstream), serviceKey));
        return this;
    }

    public WorkflowRegistrationBuilder WithChildWorkflow<TChild>(object? serviceKey = null)
        where TChild : WorkflowResource
    {
        _registration.Children.Add(new WorkflowEngine.WorkflowKey(typeof(TChild), serviceKey));
        return this;
    }
}
