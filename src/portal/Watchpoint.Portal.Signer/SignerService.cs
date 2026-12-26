using System.Text;
using Grpc.Core;
using Microsoft.Extensions.Options;
using Watchpoint.Portal.Contracts;

namespace Watchpoint.Portal.Signer;

/// <summary>
/// Signs what its own policy allows. It does not trust the portal: a portal in wrong hands gets no second licence under a number that was
/// signed already, and not more than a number of signatures an hour.
/// </summary>
internal sealed partial class SignerService(ISigningKeys keys, SignatureRecord record, IOptions<SignerOptions> options, TimeProvider time, ILogger<SignerService> logger) : LicenceSigner.LicenceSignerBase
{
    private static readonly Lock _one = new();

    public override Task<SignReply> Sign(SignRequest request, ServerCallContext context)
    {
        lock (_one)
        {
            return Task.FromResult(new SignReply { Signature = Google.Protobuf.ByteString.CopyFrom(Sign(request.Payload, request.KeyId)) });
        }
    }

    private byte[] Sign(string canonical, string keyId)
    {
        var now = time.GetUtcNow();
        var (payload, refused) = SigningPolicy.Check(canonical, now);
        if (payload is null)
        {
            LogRefused(refused!);
            throw new RpcException(new Status(StatusCode.InvalidArgument, refused!));
        }

        var data = Encoding.UTF8.GetBytes(canonical);
        var hash = SignatureRecord.Hash(data);
        if (record.HasOther(payload.LicenceId, payload.Version, hash))
        {
            LogSecondContent(payload.LicenceId, payload.Version);
            throw new RpcException(new Status(StatusCode.AlreadyExists, "version"));
        }

        if (record.Since(now.AddHours(-1)) >= options.Value.SignaturesPerHour)
        {
            LogTooMany(options.Value.SignaturesPerHour);
            throw new RpcException(new Status(StatusCode.ResourceExhausted, "limit"));
        }

        if (keys.Sign(keyId, data) is not { } signature)
        {
            LogRefused("keyId");
            throw new RpcException(new Status(StatusCode.NotFound, "keyId"));
        }

        // First on the disk, then to the portal: no signature is in the world that the file does not have.
        record.Add(new SignatureEntry(now, keyId, payload.LicenceId, payload.Version, hash));
        LogSigned(hash, keyId);
        return signature;
    }

    [LoggerMessage(6040, LogLevel.Information, "Signer signed payload {PayloadHash} with key {KeyId}")]
    private partial void LogSigned(string payloadHash, string keyId);

    [LoggerMessage(6050, LogLevel.Warning, "Signer refused a payload: {Field}")]
    private partial void LogRefused(string field);

    [LoggerMessage(6051, LogLevel.Critical, "Signer refused another content for {LicenceId} v{Version}, which it signed before")]
    private partial void LogSecondContent(string licenceId, int version);

    [LoggerMessage(6052, LogLevel.Critical, "Signer refused to sign: more than {Limit} signatures in an hour")]
    private partial void LogTooMany(int limit);
}
