using MailMonitor.Security.Redaction;

namespace MailMonitor.Security.Tests;

public sealed class SensitiveDataRedactorTests
{
    [Theory]
    [InlineData("Authorization: Bearer ya29.A0ARrdaM-secretvalue", "ya29.A0ARrdaM-secretvalue")]
    [InlineData("Proxy-Authorization: Basic dXNlcjpwYXNzd29yZA==", "dXNlcjpwYXNzd29yZA==")]
    [InlineData("authorization=Bearer abcdef123456", "abcdef123456")]
    [InlineData("{\"Authorization\": \"Bearer tok_123456789\"}", "tok_123456789")]
    [InlineData("sending Bearer eyJ0eXAiOiJKV1QifQ.eyJzdWIiOiIxIn0.c2ln to graph", "eyJ0eXAiOiJKV1QifQ")]
    [InlineData("header Basic dXNlcjpwYXNz was sent", "dXNlcjpwYXNz")]
    public void RedactsAuthorizationCredentials(string input, string secret)
    {
        var result = SensitiveDataRedactor.Redact(input);
        Assert.DoesNotContain(secret, result, StringComparison.Ordinal);
        Assert.Contains(SensitiveDataRedactor.Marker, result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("eyJhbGciOiJSUzI1NiIsImtpZCI6IjEifQ.eyJhdWQiOiJodHRwczovL2dyYXBoIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c")]
    [InlineData("token: eyJhbGciOiJub25lIn0.eyJzdWIiOiJ4In0.")]
    public void RedactsJwtLookingStrings(string input)
    {
        var result = SensitiveDataRedactor.Redact(input);
        Assert.DoesNotContain("eyJ", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://127.0.0.1:5000/cb?code=SplxlOBeZQQYbYS6WxSbIA&state=xyz", "SplxlOBeZQQYbYS6WxSbIA")]
    [InlineData("grant_type=refresh_token&refresh_token=1//0gAbCdEf&client_id=abc", "1//0gAbCdEf")]
    [InlineData("client_secret=GOCSPX-abcdef&code_verifier=dBjftJeZ4CVP", "GOCSPX-abcdef")]
    [InlineData("client_secret=GOCSPX-abcdef&code_verifier=dBjftJeZ4CVP", "dBjftJeZ4CVP")]
    [InlineData("https://host/?ACCESS_TOKEN=xyz987&x=1", "xyz987")]
    [InlineData("password=hunter2", "hunter2")]
    [InlineData("pwd = 'hunter2'", "hunter2")]
    [InlineData("passwd=hunter2;user=bob", "hunter2")]
    [InlineData("assertion=abc.def.ghi", "abc.def.ghi")]
    [InlineData("token=0123456789abcdef", "0123456789abcdef")]
    [InlineData("secret=s3cr3t", "s3cr3t")]
    [InlineData("client_secret: s3cr3tvalue", "s3cr3tvalue")]
    [InlineData("Password: hunter2", "hunter2")]
    public void RedactsUrlFormAndKeyValueParameters(string input, string secret)
    {
        var result = SensitiveDataRedactor.Redact(input);
        Assert.DoesNotContain(secret, result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Cookie: SESSIONID=abc123def; theme=dark", "abc123def")]
    [InlineData("Cookie: SESSIONID=abc123def; theme=dark", "theme=dark")]
    [InlineData("Set-Cookie: sid=abc123; HttpOnly; Expires=Wed, 21 Oct 2026 07:28:00 GMT", "abc123")]
    [InlineData("{\"Cookie\": \"sid=abc123\"}", "abc123")]
    [InlineData("x-api-token=abc987", "abc987")]
    [InlineData("X-Api-Token: abc987", "abc987")]
    [InlineData("x-goog-api-key: AIzaSyA-1234", "AIzaSyA-1234")]
    [InlineData("api_key=k3y-value", "k3y-value")]
    [InlineData("https://host/v1?apikey=k3y-value&x=1", "k3y-value")]
    [InlineData("api-key=k3y-value", "k3y-value")]
    [InlineData("Api-Key: k3y-value", "k3y-value")]
    [InlineData("session=s-123456", "s-123456")]
    [InlineData("sessionid=s-123456", "s-123456")]
    [InlineData("sid=s-123456", "s-123456")]
    public void RedactsCookiesApiKeysAndSessionIdentifiers(string input, string secret)
    {
        var result = SensitiveDataRedactor.Redact(input);
        Assert.DoesNotContain(secret, result, StringComparison.Ordinal);
        Assert.Contains(SensitiveDataRedactor.Marker, result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("jan@příklad.cz", "příklad")]
    [InlineData("Mail from jiří@example.cz arrived", "jiří")]
    [InlineData("žofie.nováková@firma.cz", "nováková")]
    [InlineData("user@xn--pklad-zsa96e.cz", "xn--pklad-zsa96e")]
    public void InternationalizedEmailAddresses_AreMasked(string input, string personalPart)
    {
        var result = SensitiveDataRedactor.Redact(input);
        Assert.DoesNotContain(personalPart, result, StringComparison.Ordinal);
        Assert.Contains("***@", result, StringComparison.Ordinal);
    }

    [Fact]
    public void InternationalizedEmailAddress_IsMaskedAsOneAddress()
    {
        Assert.Equal("Od j***@p***.cz", SensitiveDataRedactor.Redact("Od jiří@příklad.cz"));
    }

    [Fact]
    public void RedactsUrlParameter_ButKeepsOtherParameters()
    {
        var result = SensitiveDataRedactor.Redact("GET /callback?code=abc123def&state=opaque-state HTTP/1.1");
        Assert.Contains("code=[REDACTED]", result, StringComparison.Ordinal);
        Assert.Contains("state=opaque-state", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"access_token\":\"ya29.a0AfH6SM\",\"expires_in\":3599,\"token_type\":\"Bearer\"}", "ya29.a0AfH6SM")]
    [InlineData("{ \"refresh_token\" : \"1//09abc\" }", "1//09abc")]
    [InlineData("{\"id_token\":\"eyJ0eXAi.x.y\"}", "eyJ0eXAi")]
    [InlineData("{\"Password\":\"p\\\"ss\"}", "p\\\"ss")]
    [InlineData("{\"code\":12345678}", "12345678")]
    public void RedactsJsonProperties(string input, string secret)
    {
        var result = SensitiveDataRedactor.Redact(input);
        Assert.DoesNotContain(secret, result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Cookie: theme=\"dark mode\"; sid=abc123secret", "abc123secret")]
    [InlineData("Cookie: pref=\"a\"; SESSIONID=abc123secret; csrftoken=zz9secret", "abc123secret")]
    [InlineData("Cookie: pref=\"a\"; SESSIONID=abc123secret; csrftoken=zz9secret", "zz9secret")]
    [InlineData("Set-Cookie: auth=\"tok en\"; Path=/; HttpOnly", "tok en")]
    [InlineData("Set-Cookie: a=1, b=abc123secret; Secure", "abc123secret")]
    [InlineData("request cookie=sid=abc123secret; other=1", "abc123secret")]
    [InlineData("{\"Cookie\": \"pref=\\\"x\\\"; sid=abc123secret\", \"status\": 200}", "abc123secret")]
    [InlineData("{\"Set-Cookie\": [\"sid=abc123secret; HttpOnly\", \"b=zz9secret\"]}", "abc123secret")]
    [InlineData("{\"Set-Cookie\": [\"sid=abc123secret; HttpOnly\", \"b=zz9secret\"]}", "zz9secret")]
    [InlineData("\"{\\\"Cookie\\\":\\\"sid=abc123secret\\\"}\"", "abc123secret")]
    public void CookieValues_AreRedactedCompletely(string input, string secret)
    {
        var result = SensitiveDataRedactor.Redact(input);
        Assert.DoesNotContain(secret, result, StringComparison.Ordinal);
        Assert.Contains(SensitiveDataRedactor.Marker, result, StringComparison.Ordinal);
    }

    [Fact]
    public void CookieRedaction_StopsAtTheEndOfTheLine_AndKeepsOtherJsonProperties()
    {
        Assert.Equal(
            "Cookie: [REDACTED]\r\nHost: imap.example.com",
            SensitiveDataRedactor.Redact("Cookie: a=\"1\"; sid=abc\r\nHost: imap.example.com"));
        Assert.Equal(
            "{\"cookie\": \"[REDACTED]\", \"status\": 200}",
            SensitiveDataRedactor.Redact("{\"cookie\": \"a=\\\"1\\\"; sid=abc\", \"status\": 200}"));
    }

    [Theory]
    [InlineData("accessToken=ya29.secretvalue", "ya29.secretvalue")]
    [InlineData("refreshToken = 1//0gsecret", "1//0gsecret")]
    [InlineData("idToken=abc.def.secret", "abc.def.secret")]
    [InlineData("clientSecret=GOCSPX-secret", "GOCSPX-secret")]
    [InlineData("sessionId=s-123456secret", "s-123456secret")]
    [InlineData("apiKey=k3y-secret", "k3y-secret")]
    [InlineData("codeVerifier=dBjftJeZ4secret", "dBjftJeZ4secret")]
    [InlineData("AccessToken: ya29.secretvalue", "ya29.secretvalue")]
    [InlineData("refreshToken: 1//0gsecret", "1//0gsecret")]
    [InlineData("idToken: abc.def.secret", "abc.def.secret")]
    [InlineData("clientSecret: GOCSPX-secret", "GOCSPX-secret")]
    [InlineData("sessionId: s-123456secret", "s-123456secret")]
    [InlineData("session_id: s-123456secret", "s-123456secret")]
    [InlineData("Session-Id: s-123456secret", "s-123456secret")]
    [InlineData("apiKey: k3y-secret", "k3y-secret")]
    [InlineData("codeVerifier: dBjftJeZ4secret", "dBjftJeZ4secret")]
    [InlineData("{\"accessToken\":\"ya29.secretvalue\",\"expiresIn\":3599}", "ya29.secretvalue")]
    [InlineData("{\"refreshToken\": \"1//0gsecret\"}", "1//0gsecret")]
    [InlineData("{\"idToken\":\"abc.def.secret\"}", "abc.def.secret")]
    [InlineData("{\"clientSecret\":\"GOCSPX-secret\"}", "GOCSPX-secret")]
    [InlineData("{\"sessionId\":\"s-123456secret\"}", "s-123456secret")]
    [InlineData("{\"apiKey\":\"k3y-secret\"}", "k3y-secret")]
    [InlineData("{\"codeVerifier\":\"dBjftJeZ4secret\"}", "dBjftJeZ4secret")]
    public void CamelCaseSecretNames_AreRedactedInEveryForm(string input, string secret)
    {
        var result = SensitiveDataRedactor.Redact(input);
        Assert.DoesNotContain(secret, result, StringComparison.Ordinal);
        Assert.Contains(SensitiveDataRedactor.Marker, result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("The session ended after 30 minutes.")]
    [InlineData("Session: ended by the server")]
    [InlineData("token count: 1200")]
    [InlineData("The access token expired; requesting a new one.")]
    [InlineData("Refresh token rotation is enabled.")]
    [InlineData("tokenCount=12 sessionCount=3 apiVersion=2")]
    [InlineData("{\"tokenType\":\"Bearer\",\"expiresIn\":3599,\"sessionState\":\"active\"}")]
    [InlineData("The client secret is not used by public clients.")]
    [InlineData("Accept cookies? The cookie banner was dismissed.")]
    public void ProseMentioningSecretNames_IsUnchanged(string text)
    {
        Assert.Equal(text, SensitiveDataRedactor.Redact(text));
    }

    [Fact]
    public void JsonRedaction_KeepsNonSecretProperties()
    {
        var result = SensitiveDataRedactor.Redact("{\"access_token\":\"abc\",\"expires_in\":3599,\"scope\":\"IMAP.AccessAsUser.All\"}");
        Assert.Contains("\"access_token\":\"[REDACTED]\"", result, StringComparison.Ordinal);
        Assert.Contains("\"expires_in\":3599", result, StringComparison.Ordinal);
        Assert.Contains("IMAP.AccessAsUser.All", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("A001 LOGIN jdoe hunter2", "hunter2")]
    [InlineData("C: A001 LOGIN \"jdoe\" \"p a s s\"", "p a s s")]
    [InlineData("PASS hunter2", "hunter2")]
    [InlineData("C: PASS my secret pass", "my secret pass")]
    [InlineData("A002 AUTHENTICATE XOAUTH2 dXNlcj1qb2huQGV4YW1wbGUuY29tAWF1dGg9QmVhcmVyIHlhMjkAAQ==", "dXNlcj1qb2hu")]
    [InlineData("AUTH PLAIN AGpkb2UAaHVudGVyMg==", "AGpkb2UAaHVudGVyMg==")]
    [InlineData("C: dXNlcj1qb2huQGV4YW1wbGUuY29tAWF1dGg9QmVhcmVyIHlhMjk=", "dXNlcj1qb2hu")]
    [InlineData("APOP mrose c4c9334bac560ecc979e58001b3e22fb", "c4c9334bac560ecc979e58001b3e22fb")]
    public void RedactsMailProtocolCredentials(string input, string secret)
    {
        var result = SensitiveDataRedactor.Redact(input);
        Assert.DoesNotContain(secret, result, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactsUrlUserInfo()
    {
        var result = SensitiveDataRedactor.Redact("connecting to imaps://bob:s3cret@imap.example.com:993/");
        Assert.DoesNotContain("s3cret", result, StringComparison.Ordinal);
        Assert.Contains("imap.example.com:993", result, StringComparison.Ordinal);
    }

    [Fact]
    public void MultiLineProtocolLog_RedactsOnlyCredentials()
    {
        const string log = "S: * OK IMAP4rev1 ready\r\nC: A1 LOGIN bob hunter2\r\nS: A1 OK LOGIN completed\r\nC: A2 SELECT INBOX";
        var result = SensitiveDataRedactor.Redact(log);
        Assert.DoesNotContain("hunter2", result, StringComparison.Ordinal);
        Assert.Contains("S: * OK IMAP4rev1 ready", result, StringComparison.Ordinal);
        Assert.Contains("C: A2 SELECT INBOX", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("john.doe@example.com", "j***@e***.com")]
    [InlineData("a@b.org", "a***@b***.org")]
    [InlineData("x@localhost", "x***@l***")]
    [InlineData("not-an-address", "***")]
    [InlineData("@example.com", "***")]
    [InlineData("", "")]
    public void MaskEmailAddress_MasksLocalPartAndDomain(string input, string expected)
    {
        Assert.Equal(expected, SensitiveDataRedactor.MaskEmailAddress(input));
    }

    [Fact]
    public void EmailAddresses_AreMaskedByDefault_AndKeptWhenAllowed()
    {
        const string text = "Synced account john.doe@example.com successfully";
        Assert.Equal("Synced account j***@e***.com successfully", SensitiveDataRedactor.Redact(text));
        Assert.Equal(text, SensitiveDataRedactor.Redact(text, new RedactionOptions { AllowEmailAddresses = true }));
    }

    [Fact]
    public void AllowEmailAddresses_StillRedactsCredentials()
    {
        var result = SensitiveDataRedactor.Redact("user=john@example.com password=hunter2", new RedactionOptions { AllowEmailAddresses = true });
        Assert.Contains("john@example.com", result, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Sync of folder INBOX finished: 12 new, 3 deleted.")]
    [InlineData("The error code: 42 was returned by the server.")]
    [InlineData("error_code=42 status=retry")]
    [InlineData("Please login to continue.")]
    [InlineData("The bearer of bad news.")]
    [InlineData("Basic authentication is disabled for this tenant.")]
    [InlineData("tokenizer=fast mode=strict")]
    [InlineData("Connected to imap.example.com:993 using TLS 1.3")]
    [InlineData("The password field is required.")]
    [InlineData("Version 1.2.3 released")]
    [InlineData("http://example.com/path?page=2&sort=asc")]
    [InlineData("Accept cookies? session_count=3 primary-key: id")]
    [InlineData("Přijato 12 zpráv ve složce Doručená pošta.")]
    public void NormalText_IsUnchanged(string text)
    {
        Assert.Equal(text, SensitiveDataRedactor.Redact(text));
    }

    [Fact]
    public void NullAndEmpty_ReturnEmpty()
    {
        Assert.Equal(string.Empty, SensitiveDataRedactor.Redact(null));
        Assert.Equal(string.Empty, SensitiveDataRedactor.Redact(string.Empty));
        Assert.Equal("x", SensitiveDataRedactor.Redact("x", null));
    }

    [Fact]
    public void HugeAndPathologicalInput_DoesNotThrow_AndNeverLeaksSecret()
    {
        var huge = new string('a', 500_000) + " password=hunter2 " + string.Concat(Enumerable.Repeat("a@b.", 50_000));
        var result = SensitiveDataRedactor.Redact(huge);
        Assert.DoesNotContain("hunter2", result, StringComparison.Ordinal);
    }
}
