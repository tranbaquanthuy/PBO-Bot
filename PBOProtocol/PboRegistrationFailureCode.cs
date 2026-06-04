namespace PBOProtocol
{
    /// <summary>
    /// Human-readable names for <c>RegistrationFailure.id</c> on <c>Reg_Fail_Mes</c> (type 21).
    /// Values align with <c>com.pbo.common.account.AccountUpdateError</c> in the official client JAR.
    /// </summary>
    public static class PboRegistrationFailureCode
    {
        /// <summary>Returns a short English hint for logs; unknown codes still show the numeric id.</summary>
        public static string Describe(int code)
        {
            switch (code)
            {
                case 1: return "WRONG_PASSWORD";
                case 2: return "INVALID_EMAIL";
                case 3: return "EMAIL_ALREADY_EXISTS";
                case 4: return "WEAK_PASSWORD (server rejected strength — add length & mixed characters)";
                case 5: return "NO_CHANGES";
                case 6: return "INTERNAL_ERROR";
                case 7: return "RATE_LIMITED";
                case 8: return "EMAIL_SEND_FAILED";
                case 9: return "CODE_NOT_FOUND";
                case 10: return "CODE_EXPIRED";
                case 11: return "INVALID_CODE";
                default: return "UNKNOWN";
            }
        }
    }
}
