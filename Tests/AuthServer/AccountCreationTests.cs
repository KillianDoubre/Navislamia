using FluentAssertions;
using FakeItEasy;
using Navislamia.AuthServer.Accounts;

namespace Tests.AuthServer;

/// <summary><c>--create-account</c>: only an account the client can log in with is made, and never twice.</summary>
[TestFixture]
public class AccountCreationTests
{
    private IAccountService _accounts = null!;

    [SetUp]
    public void CreateAccounts() => _accounts = A.Fake<IAccountService>();

    [Test]
    public async Task ANewAccount_IsCreated()
    {
        (await AccountCreation.RunAsync(_accounts, _ => Task.FromResult(false), "tester", "secret")).Should().Be(0);

        A.CallTo(() => _accounts.CreateAccountAsync("tester", "secret")).MustHaveHappenedOnceExactly();
    }

    [Test]
    public async Task AnExistingAccount_IsLeftAlone()
    {
        (await AccountCreation.RunAsync(_accounts, _ => Task.FromResult(true), "tester", "other"))
            .Should().Be(AccountCreation.AlreadyExists);

        A.CallTo(_accounts).MustNotHaveHappened();
    }

    [Test]
    public async Task WhatTheLoginFrameCannotHold_IsRefused()
    {
        foreach (var (name, password) in new[]
                 {
                     ("", "secret"), ("two words", "secret"), ("compté", "secret"), (new string('a', 61), "secret"),
                     ("tester", ""), ("tester", "two words"), ("tester", "sécret"), ("tester", new string('a', 56)),
                 })
            (await AccountCreation.RunAsync(_accounts, _ => Task.FromResult(false), name, password)).Should().Be(2);

        A.CallTo(_accounts).MustNotHaveHappened();
        AccountCreation.Problem(new string('a', 60), new string('a', 55)).Should().BeNull();
    }
}
