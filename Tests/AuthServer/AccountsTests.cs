using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Navislamia.AuthServer.Accounts;
using Navislamia.Game.DataAccess.Entities.Auth;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using NUnit.Framework;

namespace Tests.AuthServer;

[TestFixture]
public class PasswordHasherTests
{
    [Test]
    public void Verify_returns_true_for_correct_password()
    {
        var stored = PasswordHasher.Hash("hunter2");

        PasswordHasher.Verify("hunter2", stored).Should().BeTrue();
    }

    [Test]
    public void Verify_returns_false_for_wrong_password()
    {
        var stored = PasswordHasher.Hash("hunter2");

        PasswordHasher.Verify("wrong", stored).Should().BeFalse();
    }

    [Test]
    public void Hash_is_salted_so_two_hashes_of_same_password_differ()
    {
        PasswordHasher.Hash("same").Should().NotBe(PasswordHasher.Hash("same"));
    }

    [Test]
    public void Verify_returns_false_for_malformed_stored_value()
    {
        PasswordHasher.Verify("x", "not-a-valid-hash").Should().BeFalse();
    }
}

[TestFixture]
public class AccountServiceTests
{
    [Test]
    public async Task ValidateCredentials_returns_account_for_valid_credentials()
    {
        var repo = A.Fake<IAccountRepository>();
        var account = new AccountEntity { Username = "alice", PasswordHash = PasswordHasher.Hash("pw") };
        A.CallTo(() => repo.GetByUsernameAsync("alice")).Returns(account);
        var service = new AccountService(repo);

        var result = await service.ValidateCredentialsAsync("alice", "pw");

        result.Should().BeSameAs(account);
    }

    [Test]
    public async Task A_login_renews_a_hash_made_with_fewer_turns()
    {
        var salt = new byte[16];
        var old = $"pbkdf2$1000${System.Convert.ToBase64String(salt)}${System.Convert.ToBase64String(
            System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2("pw", salt, 1000, System.Security.Cryptography.HashAlgorithmName.SHA256, 32))}";
        var repo = A.Fake<IAccountRepository>();
        A.CallTo(() => repo.GetByUsernameAsync("alice")).Returns(new AccountEntity { Id = 3, Username = "alice", PasswordHash = old });
        var service = new AccountService(repo);

        (await service.ValidateCredentialsAsync("alice", "bad")).Should().BeNull();
        A.CallTo(() => repo.SetPasswordHashAsync(A<int>._, A<string>._, A<string>._)).MustNotHaveHappened();
        (await service.ValidateCredentialsAsync("alice", "pw")).Should().NotBeNull();
        A.CallTo(() => repo.SetPasswordHashAsync(3, old, A<string>.That.Matches(hash => PasswordHasher.Verify("pw", hash) && !PasswordHasher.IsWeak(hash))))
            .MustHaveHappenedOnceExactly();
    }

    [Test]
    public async Task ValidateCredentials_returns_null_for_wrong_password()
    {
        var repo = A.Fake<IAccountRepository>();
        var account = new AccountEntity { Username = "alice", PasswordHash = PasswordHasher.Hash("pw") };
        A.CallTo(() => repo.GetByUsernameAsync("alice")).Returns(account);
        var service = new AccountService(repo);

        var result = await service.ValidateCredentialsAsync("alice", "bad");

        result.Should().BeNull();
    }

    [Test]
    public async Task ValidateCredentials_returns_null_for_unknown_account()
    {
        var repo = A.Fake<IAccountRepository>();
        A.CallTo(() => repo.GetByUsernameAsync(A<string>._)).Returns((AccountEntity?)null);
        var service = new AccountService(repo);

        var result = await service.ValidateCredentialsAsync("ghost", "pw");

        result.Should().BeNull();
    }

    [Test]
    public void The_rest_of_an_old_hash_is_spent_whatever_is_stored()
    {
        foreach (var stored in new[] { null, "", "garbage", "pbkdf2$1000$AAAA$AAAA", "pbkdf2$9999999$AAAA$AAAA", PasswordHasher.Hash("x") })
            FluentActions.Invoking(() => PasswordHasher.SpendRest("x", stored)).Should().NotThrow();
        PasswordHasher.IsWeak("pbkdf2$1000$AAAA$AAAA").Should().BeTrue();
        PasswordHasher.IsWeak(PasswordHasher.Hash("x")).Should().BeFalse();
    }
}
