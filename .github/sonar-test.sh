#!/usr/bin/env bash
set -euo pipefail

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
