import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { type FormEvent, useState } from 'react';
import { Link, useNavigate, useParams } from 'react-router';
import { type Schema, result } from '../api.ts';
import { useFormat } from '../shared/format.ts';
import { Button, Checkbox, Choice, Field, Problem, useAction } from '../shared/forms.tsx';
import { Loading, Title } from '../shared/Frame.tsx';
import { NotFound } from '../shared/NotFound.tsx';
import { useApi } from '../shared/session.tsx';
import { Row, Table } from '../shared/Table.tsx';

type Product = Schema['ProductView'];
type Kind = Schema['ItemKind'];

const kinds: Kind[] = [
  'edition',
  'feature',
  'deviceUnits',
  'desktopSeats',
  'webSeats',
  'mobileUsers',
  'nodes',
  'remoteHosts',
];
const editions = ['essential', 'professional', 'enterprise'];

/** The whole table: an order can name any of them. */
export function useProducts() {
  const api = useApi();
  return useQuery({
    queryKey: ['products'],
    queryFn: async () => {
      const all: Product[] = [];
      for (;;) {
        const after = all.at(-1)?.code;
        const page = await result(
          api.client.GET('/api/v1/products', { params: { query: after === undefined ? {} : { after } } }),
        );
        all.push(...page);
        if (page.length < 100) {
          return all;
        }
      }
    },
  });
}

/** What the product codes of the company mean for a licence. */
export function Products() {
  const t = useT();
  const format = useFormat();
  const products = useProducts();
  return (
    <>
      <Title>{t('products.title')}</Title>
      <p>{t('products.text')}</p>
      <Link to="/products/new" className="self-start underline">
        {t('products.add')}
      </Link>
      {products.error !== null && <Problem error={products.error} />}
      {products.isPending ? (
        <Loading />
      ) : (
        <Table
          label={t('products.title')}
          columns={[t('products.code'), t('sites.name'), t('products.gives'), t('requests.state')]}
        >
          {(products.data ?? []).map((product) => (
            <Row
              key={product.code}
              cells={[
                <Link key="code" to={`/products/change/${encodeURIComponent(product.code)}`} className="underline">
                  <bdi>{product.code}</bdi>
                </Link>,
                <bdi key="name">{product.name}</bdi>,
                <span key="gives">
                  {t(`licence.items.${product.kind}`)}:{' '}
                  {product.kind === 'edition' ? (
                    t(`licence.editions.${product.value ?? ''}`)
                  ) : (
                    <bdi>{product.value ?? format.number(product.amount)}</bdi>
                  )}
                </span>,
                t(product.disabled ? 'products.disabled' : 'products.sold'),
              ]}
            />
          ))}
        </Table>
      )}
    </>
  );
}

export function EditProduct() {
  const { code } = useParams();
  const products = useProducts();
  if (code === undefined) {
    return <ProductForm />;
  }
  if (products.data === undefined) {
    return products.error !== null ? <Problem error={products.error} /> : <Loading />;
  }
  const product = products.data.find((one) => one.code === code);
  return product === undefined ? <NotFound /> : <ProductForm key={code} product={product} />;
}

function ProductForm({ product }: { product?: Product }) {
  const t = useT();
  const api = useApi();
  const queries = useQueryClient();
  const navigate = useNavigate();
  const [code, setCode] = useState(product?.code ?? '');
  const [name, setName] = useState(product?.name ?? '');
  const [kind, setKind] = useState<Kind>(product?.kind ?? 'edition');
  const [edition, setEdition] = useState(product?.kind === 'edition' ? (product.value ?? '') : 'essential');
  const [feature, setFeature] = useState(product?.kind === 'feature' ? (product.value ?? '') : '');
  const [amount, setAmount] = useState(String(product?.amount ?? 1));
  const [disabled, setDisabled] = useState(product?.disabled ?? false);
  const { busy, error, run } = useAction();
  const submit = (event: FormEvent) => {
    event.preventDefault();
    void run(async () => {
      const single = kind === 'edition' || kind === 'feature';
      await result(
        api.client.PUT('/api/v1/products', {
          body: {
            code: code.trim(),
            name: name.trim(),
            kind,
            value: kind === 'edition' ? edition : kind === 'feature' ? feature.trim() : null,
            amount: single ? 1 : Number(amount),
            disabled,
          },
        }),
      );
      await queries.invalidateQueries({ queryKey: ['products'] });
      await navigate('/products');
    });
  };
  return (
    <>
      <Title>{product === undefined ? t('products.add') : product.code}</Title>
      <form className="flex max-w-md flex-col gap-4" onSubmit={submit}>
        <p>{t('products.changeText')}</p>
        {product === undefined && (
          <Field
            label={t('products.code')}
            required
            maxLength={50}
            value={code}
            onChange={(event) => setCode(event.target.value)}
          />
        )}
        <Field
          label={t('sites.name')}
          required
          maxLength={200}
          value={name}
          onChange={(event) => setName(event.target.value)}
        />
        <Choice label={t('products.gives')} value={kind} onChange={(event) => setKind(event.target.value as Kind)}>
          {kinds.map((one) => (
            <option key={one} value={one}>
              {t(`licence.items.${one}`)}
            </option>
          ))}
        </Choice>
        {kind === 'edition' ? (
          <Choice label={t('licence.edition')} value={edition} onChange={(event) => setEdition(event.target.value)}>
            {editions.map((one) => (
              <option key={one} value={one}>
                {t(`licence.editions.${one}`)}
              </option>
            ))}
          </Choice>
        ) : kind === 'feature' ? (
          <Field
            label={t('products.feature')}
            hint={t('products.featureHint')}
            required
            maxLength={100}
            value={feature}
            onChange={(event) => setFeature(event.target.value)}
          />
        ) : (
          <Field
            label={t('products.amount')}
            type="number"
            min={1}
            max={1_000_000}
            required
            value={amount}
            onChange={(event) => setAmount(event.target.value)}
          />
        )}
        <Checkbox label={t('products.disable')} checked={disabled} onChange={setDisabled} />
        {error !== undefined && <Problem error={error} />}
        <div>
          <Button type="submit" disabled={busy}>
            {t('people.save')}
          </Button>
        </div>
      </form>
    </>
  );
}
