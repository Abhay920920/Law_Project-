using System.Security.Claims;
using MVCCaseManagement.Utils;
using Xunit;

namespace MVCCaseManagement.Tests
{
    public class UserTenantExtensionsTests
    {
        [Fact]
        public void IsCentralOffice_NullOrUnauthenticated_ReturnsFalse()
        {
            ClaimsPrincipal? nullUser = null;
            Assert.False(nullUser.IsCentralOffice());

            var unauthUser = new ClaimsPrincipal(new ClaimsIdentity());
            Assert.False(unauthUser.IsCentralOffice());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("1")]
        [InlineData("2")]
        [InlineData("9")]
        public void IsCentralOffice_NonCODivisionWithoutRole_ReturnsFalse(string? divisionId)
        {
            var identity = new ClaimsIdentity("TestAuth");
            if (divisionId != null)
            {
                identity.AddClaim(new Claim("DivisionID", divisionId));
            }
            identity.AddClaim(new Claim(ClaimTypes.Role, "Division User"));

            var principal = new ClaimsPrincipal(identity);
            Assert.False(principal.IsCentralOffice());
        }

        [Theory]
        [InlineData("Admin")]
        [InlineData("CO")]
        [InlineData("CentralOffice")]
        [InlineData("CLO")]
        [InlineData("Dy CLO")]
        [InlineData("MD")]
        [InlineData("LO")]
        public void IsCentralOffice_ExecutiveRole_ReturnsTrue(string role)
        {
            var identity = new ClaimsIdentity("TestAuth");
            identity.AddClaim(new Claim(ClaimTypes.Role, role));
            identity.AddClaim(new Claim("DivisionID", "1")); // Even if assigned a division, role takes precedence

            var principal = new ClaimsPrincipal(identity);
            Assert.True(principal.IsCentralOffice());
        }

        [Theory]
        [InlineData("0")]
        [InlineData("5")]
        [InlineData("13")]
        public void IsCentralOffice_ValidCentralOfficeDivisionId_ReturnsTrue(string divisionId)
        {
            var identity = new ClaimsIdentity("TestAuth");
            identity.AddClaim(new Claim("DivisionID", divisionId));

            var principal = new ClaimsPrincipal(identity);
            Assert.True(principal.IsCentralOffice());
        }

        [Fact]
        public void IsCentralOffice_CentralOfficeUserWithDivisionUserRole_ReturnsTrue()
        {
            // Simulates actual production database record for LAW_COH (UserID 6)
            var identity = new ClaimsIdentity("TestAuth");
            identity.AddClaim(new Claim(ClaimTypes.Name, "LAW_COH"));
            identity.AddClaim(new Claim("FullName", "Central Office User"));
            identity.AddClaim(new Claim(ClaimTypes.Role, "Division User"));
            identity.AddClaim(new Claim("DivisionID", "5"));
            identity.AddClaim(new Claim("DivisionName", "Central Office"));

            var principal = new ClaimsPrincipal(identity);
            Assert.True(principal.IsCentralOffice());
            Assert.True(principal.CanAccessDivision(1)); // Statewide access to Bagalkot
            Assert.True(principal.CanAccessDivision(2)); // Statewide access to Belagavi
        }

        [Fact]
        public void IsCentralOffice_LowerCourtsCOUser_ReturnsTrue()
        {
            // Simulates actual production database record for Law_CO (UserID 16)
            var identity = new ClaimsIdentity("TestAuth");
            identity.AddClaim(new Claim(ClaimTypes.Name, "Law_CO"));
            identity.AddClaim(new Claim(ClaimTypes.Role, "Division User"));
            identity.AddClaim(new Claim("DivisionID", "13"));
            identity.AddClaim(new Claim("DivisionName", "Central Office(Lower Courts)"));

            var principal = new ClaimsPrincipal(identity);
            Assert.True(principal.IsCentralOffice());
            Assert.True(principal.CanAccessDivision(4)); // Statewide access to Chikkodi
        }

        [Fact]
        public void IsCentralOffice_DivisionController_ReturnsFalse()
        {
            // Division Controllers are strictly read-only for their division
            var identity = new ClaimsIdentity("TestAuth");
            identity.AddClaim(new Claim(ClaimTypes.Name, "DC_BGK"));
            identity.AddClaim(new Claim(ClaimTypes.Role, "Division Controller"));
            identity.AddClaim(new Claim("DivisionID", "5")); // Even if configured with div 5
            identity.AddClaim(new Claim("IsReadOnly", "true"));

            var principal = new ClaimsPrincipal(identity);
            Assert.False(principal.IsCentralOffice());
        }

        [Fact]
        public void CanAccessDivision_DivisionalUser_RestrictedToOwnDivision()
        {
            var identity = new ClaimsIdentity("TestAuth");
            identity.AddClaim(new Claim("DivisionID", "3"));
            identity.AddClaim(new Claim(ClaimTypes.Role, "Division User"));
            var principal = new ClaimsPrincipal(identity);

            Assert.True(principal.CanAccessDivision(3));
            Assert.False(principal.CanAccessDivision(1));
            Assert.False(principal.CanAccessDivision(2));
            Assert.False(principal.CanAccessDivision(0));
        }

        [Fact]
        public void CanAccessDivision_CentralOfficeUser_CanAccessAnyDivision()
        {
            var identity = new ClaimsIdentity("TestAuth");
            identity.AddClaim(new Claim("DivisionID", "0"));
            identity.AddClaim(new Claim(ClaimTypes.Role, "Admin"));
            var principal = new ClaimsPrincipal(identity);

            Assert.True(principal.CanAccessDivision(1));
            Assert.True(principal.CanAccessDivision(2));
            Assert.True(principal.CanAccessDivision(3));
            Assert.True(principal.CanAccessDivision(0));
        }
    }
}
