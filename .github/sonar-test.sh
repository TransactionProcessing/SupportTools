#!/usr/bin/env bash
set -euo pipefail

for project in \
  'CentralLogging.Tests/CentralLogging.Tests.csproj' \
  'HealthMonitoring/HealthMonitoring.Tests/HealthMonitoring.Tests.csproj' \
  'TransactionProcessing.MerchantFileProcessor.Tests/TransactionProcessing.MerchantFileProcessor.Tests.csproj' \
  'TransactionProcessing.MerchantPos.Tests/TransactionProcessing.MerchantPos.Tests.csproj'; do
  results="$GITHUB_WORKSPACE/TestResults/sonar/$(basename "$project" .csproj)"
  mkdir -p "$results"
  filter=()
  if [[ "$project" == HealthMonitoring/* ]]; then
    filter+=(--filter 'FullyQualifiedName!~ConfigurationTests')
  fi
  dotnet test "$project" --configuration Release --no-build --no-restore --results-directory "$results" \
    --collect:"XPlat Code Coverage" "${filter[@]}" -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=opencover
  if ! find "$results" -type f -name '*opencover*.xml' -print -quit | grep -q .; then
    echo "OpenCover report missing for $project" >&2
    exit 1
  fi
done
