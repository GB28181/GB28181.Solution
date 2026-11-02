﻿//-----------------------------------------------------------------------------
// Filename: SIPRequestAuthoriser.cs
//
// Description: Central location to handle SIP Request authorisation.
// 
// History:
// 08 Mar 2009	Aaron Clauson	    Created.
// 30 May 2020	Edward Chen     Updated.
// License: 
// BSD 3-Clause "New" or "Revised" License, see included LICENSE.md file.
//

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text.RegularExpressions;
using GB28181.Logger4Net;
using GB28181.Sys;
using SIPSorcery.SIP;
using SIPSorcery.Sys;

namespace GB28181.App
{
    public class SIPRequestAuthenticator
    {
        /// <summary>nonce 有效期（秒）：超过后重新挑战</summary>
        private const int NONCE_VALID_SECONDS = 300;
        /// <summary>记录保留上限，防止 401 洪水把内存撑爆</summary>
        private const int MAX_NONCE_RECORDS = 4096;

        private static ILog logger = AppState.logger;

        private sealed class NonceRecord
        {
            public string RemoteIP;
            public DateTime IssuedAt;
        }

        /// <summary>- 每个 nonce 绑定签发时的来源 IP 和签发时间，用于防重放。</summary>
        private static readonly ConcurrentDictionary<string, NonceRecord> m_issuedNonces =
            new ConcurrentDictionary<string, NonceRecord>();

        /// <summary>
        /// Authenticates a SIP request.
        /// </summary>
        public static SIPRequestAuthenticationResult AuthenticateSIPRequest(SIPEndPoint localSIPEndPoint, SIPEndPoint remoteEndPoint, SIPRequest sipRequest, SIPAccount sipAccount, SIPMonitorLogDelegate logSIPMonitorEvent)
        {
            try
            {
                if (sipAccount == null)
                {
                    return new SIPRequestAuthenticationResult(SIPResponseStatusCodesEnum.Forbidden, null);
                }
                else if (sipAccount.IsDisabled)
                {
                    logSIPMonitorEvent?.Invoke(new SIPMonitorConsoleEvent(SIPMonitorServerTypesEnum.Authoriser, SIPMonitorEventTypesEnum.DialPlan, "SIP account " + sipAccount.SIPUsername + "@" + sipAccount.SIPDomain + " is disabled for " + sipRequest.Method + ".", sipAccount.Owner));
                    return new SIPRequestAuthenticationResult(SIPResponseStatusCodesEnum.Forbidden, null);
                }
                else
                {
                    SIPAuthenticationHeader reqAuthHeader = sipRequest.Header.AuthenticationHeader;
                    if (reqAuthHeader == null)
                    {
                        // Check for IP address authentication.
                        if (!sipAccount.IPAddressACL.IsNullOrBlank())
                        {
                            SIPEndPoint uaEndPoint = (!sipRequest.Header.ProxyReceivedFrom.IsNullOrBlank()) ? SIPEndPoint.ParseSIPEndPoint(sipRequest.Header.ProxyReceivedFrom) : remoteEndPoint;
                            if (Regex.Match(uaEndPoint.GetIPEndPoint().ToString(), sipAccount.IPAddressACL).Success)
                            {
                                // Successfully authenticated
                                return new SIPRequestAuthenticationResult(true, true);
                            }
                        }

                        SIPAuthenticationHeader authHeader = new SIPAuthenticationHeader(SIPAuthorisationHeadersEnum.WWWAuthenticate, sipAccount.SIPDomain, GetNonce(remoteEndPoint));
                        return new SIPRequestAuthenticationResult(SIPResponseStatusCodesEnum.Unauthorised, authHeader);
                    }
                    else
                    {
                        // 用平台侧配置的账号/密码重算摘要，与设备上报的 response 比对。
                        // 原实现直接 return true，等于任何设备只要带一个 Authorization 头就能注册成功。
                        string requestNonce = reqAuthHeader.SIPDigest.Nonce;
                        string uri = reqAuthHeader.SIPDigest.URI;
                        string response = reqAuthHeader.SIPDigest.Response;

                        // nonce 过期、非本平台签发或来源 IP 不一致：重新挑战。
                        // 来源 IP 校验可挡住"抓包后从另一台机器重放注册"的攻击。
                        if (IsNonceStale(requestNonce, remoteEndPoint))
                        {
                            logger.Warn("SIP 鉴权失败: nonce 已过期, realm=" + sipAccount.SIPDomain + ", username=" + sipAccount.SIPUsername + ", uri=" + uri + ", nonce=" + requestNonce + ", method=" + sipRequest.Method + ".");
                            logSIPMonitorEvent?.Invoke(new SIPMonitorConsoleEvent(SIPMonitorServerTypesEnum.Authoriser, SIPMonitorEventTypesEnum.Warn, "Authentication failed stale nonce for realm=" + sipAccount.SIPDomain + ", username=" + sipAccount.SIPUsername + ", uri=" + uri + ", nonce=" + requestNonce + ", method=" + sipRequest.Method + ".", null));
                            SIPAuthenticationHeader staleNonceHeader = new SIPAuthenticationHeader(SIPAuthorisationHeadersEnum.WWWAuthenticate, sipAccount.SIPDomain, GetNonce(remoteEndPoint));
                            return new SIPRequestAuthenticationResult(SIPResponseStatusCodesEnum.Unauthorised, staleNonceHeader);
                        }

                        if (sipAccount.SIPPassword.IsNullOrBlank())
                        {
                            // 没配密码就无法校验摘要，按鉴权失败处理，不能放行。
                            logger.Warn("SIP 鉴权失败: 平台账号未配置密码, username=" + sipAccount.SIPUsername + ".");
                            SIPAuthenticationHeader noCredentialHeader = new SIPAuthenticationHeader(SIPAuthorisationHeadersEnum.WWWAuthenticate, sipAccount.SIPDomain, GetNonce(remoteEndPoint));
                            return new SIPRequestAuthenticationResult(SIPResponseStatusCodesEnum.Unauthorised, noCredentialHeader);
                        }

                        SIPAuthorisationDigest checkAuthReq = reqAuthHeader.SIPDigest;
                        checkAuthReq.SetCredentials(sipAccount.SIPUsername, sipAccount.SIPPassword, uri, sipRequest.Method.ToString());
                        string digest = checkAuthReq.GetDigest();

                        if (string.Equals(digest, response, StringComparison.OrdinalIgnoreCase))
                        {
                            // Successfully authenticated
                            return new SIPRequestAuthenticationResult(true, false);
                        }

                        logger.Warn("SIP 鉴权失败: 摘要不匹配, realm=" + sipAccount.SIPDomain + ", username=" + sipAccount.SIPUsername + ", uri=" + uri + ", nonce=" + requestNonce + ", method=" + sipRequest.Method + ".");
                        logSIPMonitorEvent?.Invoke(new SIPMonitorConsoleEvent(SIPMonitorServerTypesEnum.Authoriser, SIPMonitorEventTypesEnum.Warn, "Authentication token check failed for realm=" + sipAccount.SIPDomain + ", username=" + sipAccount.SIPUsername + ", uri=" + uri + ", nonce=" + requestNonce + ", method=" + sipRequest.Method + ".", sipAccount.Owner));
                        SIPAuthenticationHeader authHeader = new SIPAuthenticationHeader(SIPAuthorisationHeadersEnum.WWWAuthenticate, sipAccount.SIPDomain, GetNonce(remoteEndPoint));
                        return new SIPRequestAuthenticationResult(SIPResponseStatusCodesEnum.Unauthorised, authHeader);
                    }
                }
            }
            catch (Exception excp)
            {
                logSIPMonitorEvent?.Invoke(new SIPMonitorConsoleEvent(SIPMonitorServerTypesEnum.Authoriser, SIPMonitorEventTypesEnum.Error, "Exception AuthoriseSIPRequest. " + excp.Message, null));
                return new SIPRequestAuthenticationResult(SIPResponseStatusCodesEnum.InternalServerError, null);
            }
        }

        public static string GetNonce()
        {
            return GetNonce(null);
        }

        /// <summary>
        /// 生成一个新 nonce，并记录它的签发来源与时间，供校验时判断是否被重放。
        /// </summary>
        public static string GetNonce(SIPEndPoint remoteEndPoint)
        {
            PruneExpiredNonces();

            string nonce = Crypto.GetRandomInt().ToString() + Crypto.GetRandomInt().ToString();
            m_issuedNonces[nonce] = new NonceRecord
            {
                RemoteIP = GetRemoteIP(remoteEndPoint),
                IssuedAt = DateTime.Now
            };
            return nonce;
        }

        private static string GetRemoteIP(SIPEndPoint endPoint)
        {
            try
            {
                return endPoint?.GetIPEndPoint()?.Address.ToString();
            }
            catch
            {
                return null;
            }
        }

        private static void PruneExpiredNonces()
        {
            DateTime expireBefore = DateTime.Now.AddSeconds(-NONCE_VALID_SECONDS * 2);
            foreach (var kv in m_issuedNonces)
            {
                if (kv.Value.IssuedAt < expireBefore)
                {
                    m_issuedNonces.TryRemove(kv.Key, out _);
                }
            }

            // 仍然过多（例如遭 401 洪水）：按签发时间清最老的一半
            if (m_issuedNonces.Count > MAX_NONCE_RECORDS)
            {
                foreach (var kv in m_issuedNonces.OrderBy(k => k.Value.IssuedAt).Take(m_issuedNonces.Count / 2))
                {
                    m_issuedNonces.TryRemove(kv.Key, out _);
                }
            }
        }

        private static bool IsNonceStale(string nonce, SIPEndPoint remoteEndPoint)
        {
            if (nonce.IsNullOrBlank())
            {
                return true;
            }
            if (!m_issuedNonces.TryGetValue(nonce, out NonceRecord record))
            {
                return true;
            }
            if (DateTime.Now.Subtract(record.IssuedAt).TotalSeconds > NONCE_VALID_SECONDS)
            {
                return true;
            }

            // 只在能拿到来源 IP 时做绑定校验（部分调用点不带 endpoint）
            string remoteIP = GetRemoteIP(remoteEndPoint);
            if (!string.IsNullOrEmpty(record.RemoteIP) && !string.IsNullOrEmpty(remoteIP) && record.RemoteIP != remoteIP)
            {
                return true;
            }

            return false;
        }
    }
}
