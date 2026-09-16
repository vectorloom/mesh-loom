# Third-Party Data Notice

`zava-diy-products.seed.json` in this folder is derived from the **Zava DIY** sample
retail dataset published by Microsoft:

- Source repository: https://github.com/microsoft/ai-tour-26-zava-diy-dataset-plus-mcp
- License: MIT License
- Copyright (c) 2025 Dave Glover

This file contains 88 product records (one representative product per subcategory,
across all 9 top-level Zava DIY categories: Electrical, Garden & Outdoor, Hand Tools,
Hardware, Lumber & Building Materials, Paint & Finishes, Plumbing, Power Tools, and
Storage & Organization), extracted from the source repository's
`data/database/product_data.json` and reduced to the fields this sample application
actually uses (`name`, `sku`, `category`, `subcategory`, `price`, `description`,
`stockLevel`). Image paths and embedding vectors from the original dataset were
dropped — they aren't needed here.

Zava is Microsoft's fictional demo retail brand; this project does not use the Zava
name or branding anywhere else, only this one product dataset as realistic seed data
for `Inventory.Api`.

Per the MIT License, the original copyright notice and permission notice are
reproduced below:

```
MIT License

Copyright (c) 2025 Dave Glover

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```
