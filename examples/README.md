# Examples

The engine and the web UI are generic: every index is the same JSONL doc format plus a `search.json`.
What differs per solution is the converter, the bit that turns your data into docs. Converters are
meant to be written for each dataset; these are examples to start from.

Each converter writes the JSONL doc format ([Documents & tokenization](../docs/documents.md)): `id`, `title`,
`chunks` (the searchable text, in passages of up to ~160 words), `facets` (filters: strings are values to pick,
numbers get ranges and histograms) and `meta` (shown but not searched, e.g. `url` and `image` for cards).
Then build, add a `search.json` (ranking) and a `display.json` (how the [demo UI](../docs/demo.md)
shows it), and serve:

```
DocSearch build docs.jsonl data/index_mine
cp search.json display.json data/index_mine/
DocSearch serve data/index_mine --port 8769 --name "My data"
```

## amazon-products

41k Amazon products (CSV/JSONL with id, title, brand, category, category_path, price, rating,
rating_count, features, description, image_url) as a store: product cards, Department › aisle › shelf
drill-down, brand, price and star filters, sorted by reviews.

```
dotnet run examples/amazon-products/convert.cs -- products.jsonl data/amazon_products.jsonl
DocSearch build data/amazon_products.jsonl data/index_amazon
cp examples/amazon-products/*.json data/index_amazon/
DocSearch serve data/index_amazon --port 8769 --name "Amazon products"
```

## amazon-reviews-2023

The same store at scale: about 1M products, 100k from each of 10 departments of the Amazon Reviews 2023
product metadata (McAuley Lab, huggingface.co/datasets/McAuley-Lab/Amazon-Reviews-2023). The converter streams
each department straight from Hugging Face and stops once it has kept `--per` products (with a category path,
image and price), so the raw files (1–18 GB each) are never stored. Colour comes from the product details.

```
dotnet run examples/amazon-reviews-2023/convert.cs -- data/amazon23_1m.jsonl --per 100000 Electronics \
  Home_and_Kitchen Clothing_Shoes_and_Jewelry Sports_and_Outdoors Toys_and_Games Beauty_and_Personal_Care \
  Pet_Supplies Tools_and_Home_Improvement Cell_Phones_and_Accessories Grocery_and_Gourmet_Food
DocSearch build data/amazon23_1m.jsonl data/index_amazon23 --segment-chunks 800000
cp examples/amazon-reviews-2023/*.json data/index_amazon23/
DocSearch serve data/index_amazon23 --port 8770 --name "Amazon 1M"
```

Its `search.json` ranks by reviews (`boost` 1.5 x ln) and puts the category a query names first
(`categoryMatch`): "laptop" shows laptops, "tv" TVs, not their sleeves, mounts and antennas.

`--segment-chunks 800000` gives two equal segments (1.59M passages); the default cap (1M) gives 1M + 0.59M, and the
larger one sets the pace: 8% slower over a 16-query store benchmark. One segment was 10% slower: two segments
count filters in parallel.

## Wikipedia

Built into the engine as `DocSearch normalize` (MediaWiki XML dumps); see
[Wikipedia dump helpers](../docs/indexing.md#wikipedia-dump-helpers).
