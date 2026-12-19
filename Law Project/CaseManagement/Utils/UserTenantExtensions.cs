using System;
using System.Security.Claims;

namespace MVCCaseManagement.Utils
{
    /// <summary>
    /// Centralized tenant boundary and identity extension methods.
    /// Strictly enforces fail-closed multi-tenancy without modifying any business logic.
    /// Preserves full statewide visibility for Central Office and Admin roles,
    /// while strictly isolating divisional users to their designated DivisionID.
    /// </summary>
    public static class UserTenantExtensions
    {
        /// <summary>
        /// Determines whether the authenticated user represents Central Office or System Administrator.
        /// Fail-closed: missing claims, unauthenticated sessions, or null strings return false.
        /// Central Office staff (DivisionID 0, 5, 13, LAW_COH, Law_CO, executive roles) have statewide access.
        /// </summary>
        public static bool IsCentralOffice(this ClaimsPrincipal? user)
        {
            if (user?.Identity?.IsAuthenticated != true) return false;

            // 0. Division Controllers are strictly field-division read-only roles; never grant CO elevation
            var dcRoleCheck = user.FindFirst(ClaimTypes.Role)?.Value
                              ?? user.FindFirst("Role")?.Value
                              ?? user.FindFirst("RoleName")?.Value
                              ?? "";
            if (user.IsInRole("Division Controller") || user.IsInRole("DC") ||
                user.HasClaim("IsReadOnly", "true") ||
                dcRoleCheck.Contains("Division Controller", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(dcRoleCheck, "DC", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // 1. Explicit Role Check across standard NWKRTC executive roles
            if (user.IsInRole("Admin") || user.IsInRole("CO") || user.IsInRole("CentralOffice") ||
                user.IsInRole("CLO") || user.IsInRole("Dy CLO") || user.IsInRole("DyCLO") ||
                user.IsInRole("Dy_CLO") || user.IsInRole("MD") || user.IsInRole("LO") ||
                user.IsInRole("Law Officer") || user.IsInRole("Chief Law Officer") ||
                user.IsInRole("Managing Director") || user.IsInRole("Deputy Chief Law Officer"))
            {
                return true;
            }

            // Check role claim values directly in case role claim type mapping differs
            var roleClaim = user.FindFirst(ClaimTypes.Role)?.Value 
                            ?? user.FindFirst("Role")?.Value 
                            ?? user.FindFirst("RoleName")?.Value 
                            ?? "";

            if (!string.IsNullOrEmpty(roleClaim))
            {
                var roleUpper = roleClaim.ToUpperInvariant();
                if (roleUpper.Contains("ADMIN") || roleUpper.Contains("CENTRAL") ||
                    roleUpper.Contains("CLO") || roleUpper.Contains("MD") ||
                    roleUpper == "CO" || roleUpper == "LO")
                {
                    return true;
                }
            }

            // 2. Explicit Username Check (e.g. admin, LAW_COH, Law_CO, clo, md, dy_clo, lo)
            var username = user.Identity?.Name ?? user.FindFirst(ClaimTypes.Name)?.Value ?? "";
            if (username.Equals("admin", StringComparison.OrdinalIgnoreCase) ||
                username.StartsWith("LAW_CO", StringComparison.OrdinalIgnoreCase) ||
                username.Equals("md", StringComparison.OrdinalIgnoreCase) ||
                username.Equals("clo", StringComparison.OrdinalIgnoreCase) ||
                username.Equals("dy_clo", StringComparison.OrdinalIgnoreCase) ||
                username.Equals("dyclo", StringComparison.OrdinalIgnoreCase) ||
                username.Equals("lo", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // 3. Division Name Check: "Central Office" or "Central Office(Lower Courts)" or "Admin"
            var divName = user.FindFirst("DivisionName")?.Value ?? "";
            if (divName.IndexOf("Central Office", StringComparison.OrdinalIgnoreCase) >= 0 ||
                divName.Equals("Admin", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // 4. DivisionID Claim Check: strictly 0, 5, or 13 for Central Office users
            // (0 = Admin statewide, 5 = Central Office COH, 13 = Central Office Lower Courts CO)
            var divClaim = user.FindFirst("DivisionID")?.Value;
            if (!string.IsNullOrEmpty(divClaim) && int.TryParse(divClaim, out int divId) && (divId == 0 || divId == 5 || divId == 13))
            {
                // Verify user is not a divisional controller (strictly read-only for field divisions)
                if (!user.IsInRole("Division Controller") && !user.IsInRole("DC") && !user.HasClaim("IsReadOnly", "true"))
                {
                    return true;
                }
            }

            return false; // Fail-closed: non-CO users or null/missing division claims return false
        }

        /// <summary>
        /// Resolves the authenticated user's DivisionID.
        /// Returns -1 if unauthenticated or if the claim is missing/invalid.
        /// </summary>
        public static int GetDivisionId(this ClaimsPrincipal? user)
        {
            if (user?.Identity?.IsAuthenticated != true) return -1;
            var divClaim = user.FindFirst("DivisionID")?.Value;
            return int.TryParse(divClaim, out int divId) ? divId : -1;
        }

        /// <summary>
        /// Validates whether the user is authorized to access a record belonging to targetDivisionId.
        /// Central Office can access any division (or 0). Divisional users can only access their own division.
        /// </summary>
        public static bool CanAccessDivision(this ClaimsPrincipal? user, int targetDivisionId)
        {
            if (user?.Identity?.IsAuthenticated != true) return false;
            if (user.IsCentralOffice()) return true;
            int userDiv = user.GetDivisionId();
            return userDiv > 0 && userDiv == targetDivisionId;
        }
    }
}
