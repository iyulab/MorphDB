using System.Text.Json;
using MorphDB.Core.Security;
using MorphDB.Npgsql.Security;

namespace MorphDB.Tests.Unit;

/// <summary>
/// Work requested now and carried out later runs as the caller that requested it, read back from
/// what was stored. The kind of credential is part of that caller: lost on the way, a job a token
/// requested would run as a caller no credential was checked for.
/// </summary>
public class SecurityContextSnapshotTests
{
    [Theory]
    [InlineData(CallerCredential.Token)]
    [InlineData(CallerCredential.Secret)]
    [InlineData(CallerCredential.None)]
    public void The_kind_of_credential_is_read_back_as_it_was_stored(CallerCredential credential)
    {
        var stored = SecurityContextSnapshot.Write(new SecurityContext
        {
            ProjectId = Guid.NewGuid(),
            UserId = "user-42",
            IsAuthenticated = true,
            Credential = credential,
        });

        SecurityContextSnapshot.Read(stored)!.Credential.Should().Be(credential);
    }

    [Fact]
    public void A_context_stored_without_a_credential_reads_as_a_caller_none_was_checked_for()
    {
        var read = SecurityContextSnapshot.Read("""{"projectId":"7b1f6f0e-6f0a-4a43-9d39-0a3c5b3f4a11","userId":"user-42","isAuthenticated":true}""");

        read!.Credential.Should().Be(CallerCredential.None);
    }

    [Fact]
    public void A_credential_this_version_does_not_know_is_refused_rather_than_read_as_none()
    {
        var read = () => SecurityContextSnapshot.Read("""{"userId":"user-42","credential":"passkey"}""");

        read.Should().Throw<JsonException>();
    }
}
