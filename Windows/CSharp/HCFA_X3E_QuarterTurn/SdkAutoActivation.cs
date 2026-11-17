using System;
using DarraEtherCAT_Master;

namespace HCFA_X3E_QuarterTurn
{
    /// <summary>
    /// 测试环境 SDK 显式激活入口。调用方必须在当前线程主动调用。
    /// 不后台激活、不重试、不默认联网：须显式请求 + 环境变量双门都开才 Activate。
    /// </summary>
    internal static class SdkAutoActivation
    {
        private const string ACTIVATION_ALLOWED_ENVIRONMENT_VARIABLE = "DARRA_HIL_ALLOW_SDK_ACTIVATION";
        private const string ACTIVATION_CODE_ENVIRONMENT_VARIABLE = "DARRA_HIL_SDK_ACTIVATION_CODE";

        public static bool TryActivateExplicitTestEnvironment(bool explicitlyRequested, out string detail)
        {
            if (Authorization.LicenseStatus == LicenseStatus.Verified)
            {
                detail = "SDK 已激活。";
                return true;
            }

            if (!explicitlyRequested)
            {
                detail = "未显式请求测试环境 SDK 激活，未发起网络请求。";
                return false;
            }

            // 双门：允许开关 + 激活码都来自环境变量，缺一不联网。
            string activationAllowed = Environment.GetEnvironmentVariable(
                ACTIVATION_ALLOWED_ENVIRONMENT_VARIABLE);
            if (!string.Equals(activationAllowed, "1", StringComparison.Ordinal))
            {
                detail = "测试环境 SDK 激活未获环境变量明确授权，未发起网络请求。";
                return false;
            }

            string activationCode = Environment.GetEnvironmentVariable(
                ACTIVATION_CODE_ENVIRONMENT_VARIABLE);
            if (string.IsNullOrWhiteSpace(activationCode))
            {
                detail = "测试环境 SDK 激活码环境变量为空，未发起网络请求。";
                return false;
            }

            try
            {
                var result = Authorization.Activate(activationCode);
                detail = result.success ? "SDK 激活成功。" : "SDK 激活失败。";
                return result.success;
            }
            catch (Exception ex)
            {
                string stackTrace = ex.StackTrace ?? string.Empty;
                if (stackTrace.Length > 500)
                    stackTrace = stackTrace.Substring(0, 500);

                string message = RedactActivationCode(ex.Message, activationCode);
                stackTrace = RedactActivationCode(stackTrace, activationCode);
                detail = $"SDK 激活异常：{ex.GetType().Name}: {message}; 堆栈: {stackTrace}";
                return false;
            }
        }

        private static string RedactActivationCode(string value, string activationCode)
        {
            return string.IsNullOrEmpty(value)
                ? string.Empty
                : value.Replace(activationCode, "[已隐藏授权码]");
        }
    }
}
