// The cart page: GET /api/cart, then PUT / DELETE /api/cart/items/{productId}. The server keeps
// only product ids and quantities and re-reads names and prices on every response.
(function () {
  'use strict';
  const api = window.storeApi;
  const root = document.getElementById('cart');

  Vue.createApp({
    data() {
      return { cart: null, loading: true, busy: false, error: '', checkoutUrl: root.dataset.checkoutUrl };
    },
    async mounted() {
      await this.run(() => api.get('/api/cart'));
      this.loading = false;
    },
    methods: {
      money: api.money,
      async run(call) {
        this.busy = true;
        this.error = '';
        try {
          this.cart = await call();
        } catch (e) {
          this.error = Object.values(e.fieldErrors || {}).flat()[0] || e.title;
          // Show the cart as the server has it now.
          try {
            this.cart = await api.get('/api/cart');
          } catch (ignored) {
            // The banner already says what went wrong.
          }
        } finally {
          this.busy = false;
        }
      },
      update(line, value) {
        const quantity = parseInt(value, 10);
        if (!Number.isFinite(quantity) || quantity < 1) {
          return this.remove(line.productId);
        }
        return this.run(() => api.put('/api/cart/items/' + line.productId, { quantity }));
      },
      remove(productId) {
        return this.run(() => api.del('/api/cart/items/' + productId));
      },
      async removeUnavailable() {
        for (const productId of this.cart.unavailable) {
          await this.remove(productId);
        }
      },
    },
  }).mount('#cart');
})();
