using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using MiniChess.Protocol;

namespace MiniChess.Server.Users;

/// <summary>
/// 사용자 DB(MySQL)의 표: accounts(Account), auth_identities(AuthIdentity), password_credentials(PasswordCredential), access_tokens(AccessToken).
/// 표와 열 이름은 소문자와 밑줄로 쓴다(MySQL 은 OS 에 따라 표 이름의 대소문자를 다르게 다룬다).
/// 비교가 정확해야 하는 값(Id, 해시)은 ascii_bin 이라 대소문자를 구분한다. 닉네임은 DB 기본(utf8mb4)이다. 비밀번호 해시와 솔트는 고정 길이 바이트다.
/// 모델을 바꾸면 마이그레이션을 만든다(README "DB 스키마 변경"). 만들지 않으면 MigrationTests 가 실패한다.
/// </summary>
public sealed class UsersDbContext : DbContext
{
    private const string Ascii = "ascii";
    private const string AsciiExact = "ascii_bin";

    public UsersDbContext(DbContextOptions<UsersDbContext> options) : base(options)
    {
    }

    internal DbSet<Account> Accounts => Set<Account>();

    internal DbSet<AuthIdentity> AuthIdentities => Set<AuthIdentity>();

    internal DbSet<PasswordCredential> PasswordCredentials => Set<PasswordCredential>();

    internal DbSet<AccessToken> AccessTokens => Set<AccessToken>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasCharSet("utf8mb4");

        model.Entity<Account>(account =>
        {
            account.ToTable("accounts");
            account.Property(a => a.PlayerId).HasMaxLength(PlayerIds.Length).IsFixedLength().HasCharSet(Ascii).UseCollation(AsciiExact);
            account.HasIndex(a => a.PlayerId).IsUnique();
            account.Property(a => a.Nickname).HasMaxLength(Nicknames.MaxLength);
            account.HasMany(a => a.Identities).WithOne(i => i.Account).HasForeignKey(i => i.AccountId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<AuthIdentity>(identity =>
        {
            identity.ToTable("auth_identities");
            identity.Property(i => i.Provider).HasMaxLength(16).HasCharSet(Ascii).UseCollation(AsciiExact);
            identity.Property(i => i.Subject).HasMaxLength(255).HasCharSet(Ascii).UseCollation(AsciiExact);
            identity.HasIndex(i => new { i.Provider, i.Subject }).IsUnique();
            identity.HasOne(i => i.Password).WithOne(p => p.Identity).HasForeignKey<PasswordCredential>(p => p.IdentityId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<PasswordCredential>(password =>
        {
            password.ToTable("password_credentials");
            password.HasKey(p => p.IdentityId);
            password.Property(p => p.Algorithm).HasMaxLength(32).HasCharSet(Ascii).UseCollation(AsciiExact);
            password.Property(p => p.Salt).HasMaxLength(PasswordHasher.SaltBytes).IsFixedLength();
            password.Property(p => p.Hash).HasMaxLength(PasswordHasher.HashBytes).IsFixedLength();
        });

        model.Entity<AccessToken>(token =>
        {
            token.ToTable("access_tokens");
            token.HasKey(t => t.TokenHash);
            token.Property(t => t.TokenHash).HasMaxLength(Secrets.HashLength).IsFixedLength().HasCharSet(Ascii).UseCollation(AsciiExact);
            token.HasOne(t => t.Account).WithMany().HasForeignKey(t => t.AccountId).OnDelete(DeleteBehavior.Cascade);
            // 만료된 줄을 주기적으로 지울 때 표 전체를 훑지 않게 한다(AccountService.DeleteExpiredAccessTokensAsync).
            token.HasIndex(t => t.ExpiresAt);
        });

        foreach (var entity in model.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
                property.SetColumnName(SnakeCase(property.Name));
        }
    }

    /// <summary>PlayerId → player_id.</summary>
    private static string SnakeCase(string name) => Regex.Replace(name, "(?<=[a-z0-9])([A-Z])", "_$1").ToLowerInvariant();
}
