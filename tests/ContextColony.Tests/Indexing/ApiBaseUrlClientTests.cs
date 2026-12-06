using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Indexing.Pipeline;

namespace ContextColony.Tests.Indexing;

/// <summary>
/// Mobile/web clients that call a backend through a configured base URL (<c>https://host/api/</c>) with relative
/// paths, the way a React Native app built on a shared API base class does.
/// </summary>
public class ApiBaseUrlClientTests
{
    private const string CartService = """
        import {PortalApi} from './portalApi';

        class CartService extends PortalApi {
          list() {
            return this.request('Cart');
          }
          count() {
            return this.request('Cart/count');
          }
          async save(locationId, choices) {
            return await this.request(`Cart/${Number(locationId)}`, 'PUT', choices);
          }
          async remove(locationId) {
            return this.request(`Cart/${Number(locationId)}`, 'DELETE');
          }
          async send(path, method) {
            return this.request('Checkout/Payment', method);
          }
        }
        export const cartService = new CartService();
        """;

    [Fact]
    public void Service_class_on_an_api_base_class_consumes_relative_routes()
    {
        var r = AnalyzerTestKit.Analyze("src/services/cartService.js", CartService);
        var consumed = r.Keys(GraphEdgeKind.Consumes);
        Assert.Contains("endpoint:GET /cart", consumed);
        Assert.Contains("endpoint:GET /cart/count", consumed);
        Assert.Contains("endpoint:PUT /cart/{}", consumed);
        Assert.Contains("endpoint:DELETE /cart/{}", consumed);
        Assert.Contains("endpoint:ANY /checkout/payment", consumed); // method passed as a variable
    }

    [Fact]
    public void Plain_classes_calling_this_get_are_not_http_clients()
    {
        const string code = """
            class Settings extends Component {
              load() { return this.get('theme'); }
            }
            class Cache { read() { return this.get('Cart'); } }
            """;
        var r = AnalyzerTestKit.Analyze("src/settings.js", code);
        Assert.Empty(r.Facts(GraphEdgeKind.Consumes));
    }

    [Fact]
    public void Base_url_glued_to_a_relative_path_is_a_route()
    {
        const string code = """
            import axios from 'axios';
            import {apiFetch} from './apiClient';
            const API_BASE = appConfig.expo?.extra?.apiBaseUrl ?? '';
            export function guest() { return axios.post(`${API_BASE}Auth/GuestToken`, undefined, {timeout: 30000}); }
            export async function accept(id) {
              return apiFetch(`${API_BASE}PosRemotePayment/Accept`, { method: 'POST', body: JSON.stringify({ id }) });
            }
            export function hello(user) { return axios.get(`${user}profile`); }
            """;
        var r = AnalyzerTestKit.Analyze("src/services/pos.js", code);
        var consumed = r.Keys(GraphEdgeKind.Consumes);
        Assert.Contains("endpoint:POST /auth/guesttoken", consumed);
        Assert.Contains("endpoint:POST /posremotepayment/accept", consumed);
        Assert.DoesNotContain(consumed, k => k.Contains("profile", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("GET", "cart", "GET", "api/cart", true)]
    [InlineData("POST", "auth/guesttoken", "POST", "api/auth/guesttoken", true)]
    [InlineData("PUT", "cart/{}", "PUT", "api/v1/cart/{}", true)]
    [InlineData("GET", "cart", "GET", "admin/cart", false)]       // arbitrary prefix, not a base path
    [InlineData("GET", "cart", "GET", "api/v1/store/cart", false)] // more than two extra segments
    [InlineData("GET", "{}", "GET", "api/{}", false)]              // nothing literal in common
    [InlineData("GET", "cart", "POST", "api/cart", false)]         // method mismatch
    [InlineData("GET", "customers/{}", "GET", "api/customers/phone", false)] // a client placeholder is not the literal "phone"
    public void Consumer_route_relative_to_the_api_base_path(string cm, string consumer, string pm, string provider, bool matches)
    {
        var conf = CrossRepositoryResolver.MatchEndpoint(cm, consumer.Split('/'), pm, provider.Split('/'));
        Assert.Equal(matches, conf > 0);
    }

    [Fact]
    public void Repositories_with_their_own_backend_do_not_get_base_prefix_matching()
    {
        var conf = CrossRepositoryResolver.MatchEndpoint("GET", ["customers", "{}"], "GET", ["api", "customers", "{}"], allowBasePrefix: false);
        Assert.Equal(0, conf);
    }

    [Theory]
    [InlineData("customers/dashboard/{}", "customers/{}/history", false)] // placeholders crossed
    [InlineData("employee/location/{}", "employee/{}/stats", false)]
    [InlineData("order/refund", "{}/refund", false)]                      // only one literal in common
    [InlineData("api/orders/{}/cancel", "api/orders/{}/cancel", true)]
    [InlineData("api/orders/42/cancel", "api/orders/{}/cancel", true)]    // provider placeholder, 3 literals agree
    public void Same_length_routes_need_plausible_placeholders(string consumer, string provider, bool matches)
    {
        var conf = CrossRepositoryResolver.MatchEndpoint("GET", consumer.Split('/'), "GET", provider.Split('/'));
        Assert.Equal(matches, conf > 0);
    }
}
