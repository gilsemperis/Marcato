# Multi-stage build for the ExpenseFlow host.
# Build context is the repo root (see compose's build.context = ../../..)
# so the Dockerfile can reach src/, samples/, and the slnx.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy only what's needed to restore for caching: project files first.
COPY src/Marcato.PetriNet/Marcato.PetriNet.csproj                                 src/Marcato.PetriNet/
COPY src/Marcato.WorkflowNet/Marcato.WorkflowNet.csproj                           src/Marcato.WorkflowNet/
COPY src/Marcato.WorkflowNet.Kafka/Marcato.WorkflowNet.Kafka.csproj               src/Marcato.WorkflowNet.Kafka/
COPY src/Marcato.WorkflowNet.Postgres/Marcato.WorkflowNet.Postgres.csproj         src/Marcato.WorkflowNet.Postgres/
COPY samples/ExpenseFlow/Workflow/ExpenseFlow.Workflow.csproj                     samples/ExpenseFlow/Workflow/
COPY samples/ExpenseFlow/Host/ExpenseFlow.Host.csproj                             samples/ExpenseFlow/Host/
COPY NuGet.Config .
# NuGet.Config declares a local-feed source; ExpenseFlow consumes nothing from it
# (all deps are ProjectReferences + nuget.org), but NuGet aborts restore (NU1301)
# if a configured source path is missing. An empty dir is a valid, unused feed.
RUN mkdir -p nuget-local

RUN dotnet restore samples/ExpenseFlow/Host/ExpenseFlow.Host.csproj

# Copy the rest and publish.
COPY src/ src/
COPY samples/ExpenseFlow/ samples/ExpenseFlow/

RUN dotnet publish samples/ExpenseFlow/Host/ExpenseFlow.Host.csproj \
    -c Release -o /app/publish --no-restore

# Runtime image — slimmer than the SDK.
FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "ExpenseFlow.Host.dll"]
