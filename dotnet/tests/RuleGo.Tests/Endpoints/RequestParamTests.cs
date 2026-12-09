using System.Net.WebSockets;
using Microsoft.AspNetCore.Http;
using RuleGo.Endpoints.Rest;
using RuleGo.Endpoints.WebSocket;
namespace RuleGo.Tests.Endpoints;

/// <summary>GetParam as Go's endpoints answer it: the route argument, else Request.FormValue (url-encoded body, then query, first value).</summary>
public class RequestParamTests
{
    private static HttpContext Http(string query, string? contentType = null)
    {
        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString(query);
        http.Request.ContentType = contentType;
        return http;
    }

    private static Dictionary<string, string> Args(params (string, string)[] args) => args.ToDictionary(a => a.Item1, a => a.Item2);

    [Theory]
    [InlineData("id", "7")]
    [InlineData("q", "body")]
    [InlineData("only", "query")]
    [InlineData("multi", "a")]
    [InlineData("none", "")]
    [InlineData("empty", "fromQuery")]
    public void Rest_RouteThenFormThenQuery(string key, string expected)
    {
        var http = Http("?q=query&only=query&multi=a&multi=b&empty=fromQuery", "application/x-www-form-urlencoded; charset=utf-8");
        var request = new RestRequestMessage(http, Args(("id", "7"), ("empty", "")), "q=body"u8.ToArray(), new Metadata());
        Assert.Equal(expected, request.GetParam(key));
    }

    [Fact]
    public void Rest_BodyIsNotAFormUnlessUrlEncoded()
    {
        var request = new RestRequestMessage(Http("?q=query", "application/json"), Args(), "q=body"u8.ToArray(), new Metadata());
        Assert.Equal("query", request.GetParam("q"));
    }

    [Theory]
    [InlineData("id", "7")]
    [InlineData("q", "a")]
    [InlineData("none", "")]
    public void WebSocketServer_RouteThenQuery(string key, string expected)
    {
        var request = new WsRequest([], WebSocketMessageType.Text, "/ws", Http("?q=a&q=b"), Args(("id", "7")), new Metadata());
        Assert.Equal(expected, request.GetParam(key));
    }

    [Fact]
    public void WebSocketClient_ReadsMetadata()
    {
        var request = new WsClientRequest([], WebSocketMessageType.Text, "srv", new Metadata { ["k"] = "v" });
        Assert.Equal(("v", ""), (request.GetParam("k"), request.GetParam("x")));
    }
}
