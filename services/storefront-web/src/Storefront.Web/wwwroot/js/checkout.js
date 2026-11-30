// Checkout: the order summary, the shipping form and a test payment method, POST /api/checkout.
// The summary (GET /api/checkout/summary) is the server's snapshot of this checkout: the order is
// placed at exactly the prices shown here, from the server's copy; the browser sends only the form.
// Field errors from the BFF's ProblemDetails show under their fields. If a price changed while
// the customer was checking out, Orders.Api refuses the order and the page lists the new prices
// and sends them back to the cart (Milestone 6b).
(function () {
  'use strict';
  const api = window.storeApi;

  Vue.createApp({
    data() {
      return {
        cart: null,
        paymentMethods: [],
        paymentMethodToken: '',
        shipping: { recipientName: '', address: '' },
        fieldErrors: {},
        error: '',
        priceChanges: [],
        loading: true,
        placing: false,
      };
    },
    async mounted() {
      try {
        const [, methods] = await Promise.all([this.loadSummary(), api.get('/api/checkout/payment-methods')]);
        this.paymentMethods = methods;
      } catch (e) {
        this.error = e.title;
      } finally {
        this.loading = false;
      }
    },
    methods: {
      money: api.money,
      // A new summary after a refusal is a new snapshot: fresh prices and a new attempt.
      async loadSummary() {
        const cart = await api.get('/api/checkout/summary');
        this.cart = cart;
        if (cart.unavailable.length) {
          this.error = 'Some items in your cart are no longer available. Remove them from your cart first.';
        }
      },
      fieldError(field) {
        const messages = this.fieldErrors[field];
        return messages && messages.length ? messages[0] : '';
      },
      async placeOrder() {
        this.placing = true;
        this.error = '';
        this.priceChanges = [];
        this.fieldErrors = {};
        try {
          const result = await api.post('/api/checkout', {
            paymentMethodToken: this.paymentMethodToken,
            shipping: this.shipping,
          });
          window.location.href = '/orders/' + result.orderId;
        } catch (e) {
          if (e.problem && (e.problem.type === '/problems/price-changed' || e.problem.type === '/problems/cart-changed')) {
            this.priceChanges = e.problem.priceChanges || [];
            this.error = e.title;
            try {
              await this.loadSummary();
            } catch (reload) {
              this.error = reload.title;
            }
            this.placing = false;
            return;
          }
          this.fieldErrors = e.fieldErrors || {};
          // Field-level problems show under their fields; anything else in the banner.
          const unplaced = Object.keys(this.fieldErrors).filter(
            (k) => !['shipping.recipientName', 'shipping.address', 'paymentMethodToken'].includes(k));
          this.error = Object.keys(this.fieldErrors).length && unplaced.length === 0
            ? e.title
            : (unplaced.length ? this.fieldErrors[unplaced[0]][0] : e.title);
          this.placing = false;
        }
      },
    },
  }).mount('#checkout');
})();
