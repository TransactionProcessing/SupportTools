using FileProcessor.Client;
using FileProcessor.DataTransferObjects;
using FileProcessor.DataTransferObjects.Responses;
using TransactionProcessing.UnionResults;
using TransactionProcessing.MerchantFileProcessor.Configuration;
using TransactionProcessing.MerchantFileProcessor.FileBuilding;
using TransactionProcessing.MerchantFileProcessor.Services;
using Results = TransactionProcessing.UnionResults.Results;

namespace TransactionProcessing.MerchantFileProcessor.Clients;

public interface IFileProcessingClient
{
    Task<Result<Guid>> Upload(MerchantOptions merchant,
                              ContractOptions contract,
                              string accessToken,
                              GeneratedFile file,
                              CancellationToken cancellationToken);

    Task<Result<FileProcessingStatusSnapshot>> GetFileStatus(string accessToken,
                                                             Guid estateId,
                                                             Guid fileId,
                                                             CancellationToken cancellationToken);
}

public sealed class FileProcessingClient(
    Func<IFileProcessorClient> createFileProcessorClient,
    IMerchantProcessingConfigurationState configurationState) : IFileProcessingClient
{
    public async Task<Result<Guid>> Upload(MerchantOptions merchant,
                                           ContractOptions contract,
                                           string accessToken,
                                           GeneratedFile file,
                                           CancellationToken cancellationToken)
    {
        var options = configurationState.Current;
        FileProfileOptions? fileProfile = options.FileProfiles.FirstOrDefault(profile => profile.FileProfileId.Equals(file.FileProfileId, StringComparison.OrdinalIgnoreCase));

        if (fileProfile is null)
        {
            return new Error(ErrorType.Failure, $"Generated file references unknown file profile '{file.FileProfileId}'.");
        }

        UploadFileRequest request = new UploadFileRequest
        {
            EstateId = merchant.GetEstateGuid(),
            MerchantId = merchant.GetMerchantGuid(),
            UserId = options.FileProcessing.GetUserGuid(),
            FileProfileId = fileProfile.GetFileProcessorFileProfileGuid(),
            UploadDateTime = DateTime.UtcNow
        };

        Result<Guid> result = await createFileProcessorClient().UploadFile(accessToken, file.FileName, file.Content, request, cancellationToken);

        if (!result.IsSuccess())
        {
            return new Error(ErrorType.Failure, $"File processor client failed to upload file '{file.FileName}'.");
        }

        return result;
    }

    public async Task<Result<FileProcessingStatusSnapshot>> GetFileStatus(string accessToken,
                                                                          Guid estateId,
                                                                          Guid fileId,
                                                                          CancellationToken cancellationToken)
    {
        Result<FileDetails> result = await createFileProcessorClient().GetFile(accessToken, estateId, fileId, cancellationToken);

        if (result.Value is not Success<FileDetails> { Value: { } fileDetails })
        {
            return new Error(ErrorType.Failure, $"File processor client failed to retrieve status for file '{fileId}'.");
        }

        FileProcessingLineStatusSnapshot[] lineStatuses = fileDetails.FileLines?.OrderBy(line => line.LineNumber).Select(MapLineStatus).ToArray() ?? [];

        return Results.Ok(new FileProcessingStatusSnapshot(fileDetails.ProcessingCompleted || AreAllLinesResolved(lineStatuses), lineStatuses));
    }

    private static FileProcessingLineStatusSnapshot MapLineStatus(FileLine line) => new(line.LineNumber, line.LineData, line.ProcessingResult.ToString(), string.IsNullOrWhiteSpace(line.RejectionReason) ? null : line.RejectionReason, line.TransactionId == Guid.Empty ? null : line.TransactionId);

    private static bool AreAllLinesResolved(IEnumerable<FileProcessingLineStatusSnapshot> lines)
    {
        bool hasLines = false;

        foreach (FileProcessingLineStatusSnapshot line in lines)
        {
            hasLines = true;

            if (line.ProcessingStatus.Equals(FileLineStatuses.Unknown, StringComparison.OrdinalIgnoreCase) || line.ProcessingStatus.Equals(FileLineStatuses.NotProcessed, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return hasLines;
    }
}
