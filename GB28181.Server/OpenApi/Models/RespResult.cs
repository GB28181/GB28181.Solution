﻿#nullable enable

namespace GB28181.Server.OpenApi.Models;

/// <summary>
/// 统一接口返回体：{ respCode, respMsg, data }。
/// 格式对齐查数智能体 Agent 的 RespResult 约定，供 /open/api RESTful 接口统一使用。
/// </summary>
public class RespResultData
{
    /// <summary>业务码：与 HTTP 状态码同名（200 成功 / 400 参数有误 / 404 不存在 / 409 重复 / 500 内部错误）。</summary>
    public string respCode { get; set; } = ResponseCode.SUCCESS;
    /// <summary>提示信息：成功固定"操作成功"；失败取返回的 message/error，缺省用状态码默认文案。</summary>
    public string respMsg { get; set; } = ResponseCode.SUCCESS_MSG;
    /// <summary>业务数据：成功时为原返回体；无数据时为 ""。</summary>
    public object? data { get; set; } = string.Empty;
}

/// <summary>业务码与默认文案。</summary>
public static class ResponseCode
{
    /// <summary>操作成功</summary>
    public const string SUCCESS = "200";
    public const string SUCCESS_MSG = "操作成功";

    /// <summary>参数有误</summary>
    public const string DATA_ERROR = "400";
    public const string DATA_ERROR_MSG = "请求参数有误";

    /// <summary>未授权</summary>
    public const string NOT_GRANT = "401";
    public const string NOT_GRANT_MSG = "未授权";

    /// <summary>资源不存在或不可用</summary>
    public const string NOT_FOUND = "404";
    public const string NOT_FOUND_MSG = "资源不存在或不可用";

    /// <summary>数据重复</summary>
    public const string REPEAT = "409";
    public const string REPEAT_MSG = "数据重复";

    /// <summary>设备当前不可用（已注册但离线，指令无法下发）</summary>
    public const string UNAVAILABLE = "503";
    public const string UNAVAILABLE_MSG = "设备当前不可用";

    /// <summary>服务器内部错误</summary>
    public const string System_ERROR = "500";
    public const string System_ERROR_MSG = "服务器内部错误";
}

/// <summary>统一返回体工厂。</summary>
public static class RespResult
{
    /// <summary>成功返回。</summary>
    public static RespResultData Sucess(object? rtnData = null) => new()
    {
        respCode = ResponseCode.SUCCESS,
        respMsg = ResponseCode.SUCCESS_MSG,
        data = rtnData ?? string.Empty
    };

    /// <summary>失败返回。</summary>
    public static RespResultData Faild(string responseMessage = "", string? responseCode = null, object? rtnData = null) => new()
    {
        respCode = responseCode ?? ResponseCode.System_ERROR,
        respMsg = responseMessage,
        data = rtnData ?? string.Empty
    };
}
