#!/usr/bin/env bash
set -euo pipefail

export ASPNETCORE_ENVIRONMENT=Production

case "${1:-}" in
  restore)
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
    ;;
  *)
    echo "Usage: $0 {restore|build}" >&2
    exit 2
    ;;
esac
