#!/usr/bin/env bash
set -euo pipefail

export ASPNETCORE_ENVIRONMENT=Production

case "${1:-}" in
  restore)
    dotnet tool install --global dotnet-coverage
    sources=()
    if [ -n "$PUBLIC_FEED" ]; then sources+=(--source "$PUBLIC_FEED"); fi
    if [ -n "$PRIVATE_FEED" ]; then sources+=(--source "$PRIVATE_FEED"); fi
    dotnet restore "CentralLogging.Tests/CentralLogging.Tests.csproj" "${sources[@]}"
    dotnet restore "HealthMonitoring/HealthMonitoring.Tests/HealthMonitoring.Tests.csproj" "${sources[@]}"
    dotnet restore "TransactionProcessing.MerchantFileProcessor.Tests/TransactionProcessing.MerchantFileProcessor.Tests.csproj" "${sources[@]}"
    dotnet restore "TransactionProcessing.MerchantPos.Tests/TransactionProcessing.MerchantPos.Tests.csproj" "${sources[@]}"
    dotnet restore "StreamManagementTool/StreamManagementTool.csproj" "${sources[@]}"
    dotnet restore "TransactionProcessor.SystemSetupTool/TransactionProcessor.SystemSetupTool.csproj" "${sources[@]}"
    dotnet restore "ScheduledTasks/DailySupportCheck/KurrentDbClient/KurrentDbClient.csproj" "${sources[@]}"
    dotnet restore "SqlServerAgentJobDeploymentTool/SqlServerAgentJobDeploymentTool.csproj" -p:EnableWindowsTargeting=true "${sources[@]}"
    printf '%s' "$DOCKER_PASSWORD" | docker login --username "$DOCKER_USERNAME" --password-stdin
    ;;
  build)
    dotnet build "CentralLogging.Tests/CentralLogging.Tests.csproj" --configuration Release --no-restore
    dotnet build "HealthMonitoring/HealthMonitoring.Tests/HealthMonitoring.Tests.csproj" --configuration Release --no-restore
    dotnet build "TransactionProcessing.MerchantFileProcessor.Tests/TransactionProcessing.MerchantFileProcessor.Tests.csproj" --configuration Release --no-restore
    dotnet build "TransactionProcessing.MerchantPos.Tests/TransactionProcessing.MerchantPos.Tests.csproj" --configuration Release --no-restore
    dotnet build "StreamManagementTool/StreamManagementTool.csproj" --configuration Release --no-restore
    dotnet build "TransactionProcessor.SystemSetupTool/TransactionProcessor.SystemSetupTool.csproj" --configuration Release --no-restore
    dotnet build "ScheduledTasks/DailySupportCheck/KurrentDbClient/KurrentDbClient.csproj" --configuration Release --no-restore
    dotnet build "SqlServerAgentJobDeploymentTool/SqlServerAgentJobDeploymentTool.csproj" --configuration Release --no-restore -p:EnableWindowsTargeting=true
    if [ "$GITHUB_EVENT_NAME" = "pull_request" ] || [ "$GITHUB_EVENT_NAME" = "push" ]; then
      mkdir -p TestResults/sonar
      for project in \
        "CentralLogging.Tests/CentralLogging.Tests.csproj" \
        "HealthMonitoring/HealthMonitoring.Tests/HealthMonitoring.Tests.csproj" \
        "TransactionProcessing.MerchantFileProcessor.Tests/TransactionProcessing.MerchantFileProcessor.Tests.csproj" \
        "TransactionProcessing.MerchantPos.Tests/TransactionProcessing.MerchantPos.Tests.csproj"; do
        report="$GITHUB_WORKSPACE/TestResults/sonar/$(basename "$project" .csproj).xml"
        test_args=""
        if [[ "$project" == HealthMonitoring/* ]]; then
          test_args="--filter FullyQualifiedName!~ConfigurationTests"
        fi
        dotnet-coverage collect "dotnet test $project --configuration Release --no-build --no-restore $test_args" --output-format xml --output "$report"
        if [ ! -s "$report" ]; then
          echo "Coverage report missing for $project" >&2
          exit 1
        fi
      done
    fi
    ;;
  *)
    echo "Usage: $0 {restore|build}" >&2
    exit 2
    ;;
esac
