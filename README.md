# City Fly

Aplicativo em Blazor Server e ASP.NET Core 10 para consultar passagens de aviões, helicópteros e outras aeronaves com posição disponível. A página tem busca por cidade ou endereço e interface em português e inglês.

## Executar

```powershell
dotnet run --project CityFly.csproj --launch-profile http
```

Abra http://localhost:5095. São Roque, SP, começa a ser monitorada na inicialização. Para consultar outro local, escolha o país, informe o estado se desejar, digite a cidade ou o endereço e pressione Enter. Quando a busca encontra mais de um resultado, a página exibe uma lista de locais para seleção.

Na busca por **Cidade** ou **Endereço**, escolha **Ontem**, **Semana passada**, **Mês passado** ou **Escolher datas** para consultar sobrevoos anteriores ao início do monitoramento local. Semana passada vai de segunda a domingo. Mês passado é o mês civil anterior. O intervalo personalizado aceita até 31 dias terminando até ontem. As datas seguem o fuso horário local pesquisado.

## Hospedar

### Com Docker (recomendado para VPS / Oracle Cloud)

A imagem funciona tanto em arquiteturas **x64 (AMD)** quanto **ARM64 (Ampere)**, com `ServerGarbageCollection` desativado, limite de heap configurado para instâncias pequenas (384 MB por padrão, ajustável via `DOTNET_GCHeapHardLimit`), chaves de DataProtection salvas junto ao volume de dados e suporte a proxy reverso (`ForwardedHeaders`).

```bash
docker build -t cityfly .
docker run -d --name cityfly --restart unless-stopped \
  -p 127.0.0.1:8080:8080 \
  -v cityfly_data:/app/App_Data \
  -e Sources__Contact=seu-email@exemplo.com \
  cityfly
```

Coloque um proxy HTTPS (como Caddy ou Nginx) apontando para `127.0.0.1:8080` com **WebSockets** habilitados para o Blazor Server. O endpoint `/health` retorna `200 OK` para monitoramento.

### Sem Docker

```powershell
dotnet publish CityFly.csproj -c Release -o .\publish
```

No serviço de hospedagem, execute `dotnet CityFly.dll` a partir da pasta publicada, com runtime ASP.NET Core 10. Use um endereço público HTTPS e habilite WebSockets no proxy ou no serviço de hospedagem para o Blazor Server. Mantenha o processo ativo para coletar o histórico e **use um volume persistente** para `App_Data` ou configure `Tracking__Database` com o caminho do arquivo SQLite no volume. Use uma instância do coletor por banco e por cota de API.

| Variável de ambiente | Finalidade |
| --- | --- |
| `Sources__Contact` | E-mail de contato do operador para identificar consultas aos serviços públicos. |
| `Sources__Nominatim` | URL de um Nominatim próprio ou contratado, caso o tráfego supere a política da instância pública. |
| `Sources__AdsbLolKey` | Chave opcional do ADS-B.lol. Sem chave, a API aceita consultas anônimas. |
| `Sources__FlyItalyKey` | Chave opcional do FlyItalyADSB. Quando definida, seleciona esse provedor. |
| `Sources__HistoricalAdsb` | URL opcional de um endpoint ClickHouse compatível com a tabela `planes_mercator` e o usuário de leitura `website`. O padrão é o endpoint público do adsb.exposed, sem chave. |
| `Tracking__DailyRequests` | Orçamento de consultas por dia. O padrão é 450 sem chave, 900 com chave ADS-B.lol e 8.400 com FlyItalyADSB. Ajuste conforme o plano contratado. |

A cota é dividida entre regiões ativas. Com o acesso anônimo e uma região ativa, o intervalo entre coletas é de cerca de três minutos. São Roque fica ativa continuamente. Outras cidades ficam ativas enquanto consultadas e por uma hora após a última consulta. As buscas de local são feitas sob demanda, sem autocompletar, e as respostas ficam em cache. O endereço digitado vai para o geocodificador para localizar o ponto e fica fora do SQLite.

## Como interpretar a lista

- **Sobre a cidade** indica uma posição recente dentro do município. Quando a base geográfica fornece apenas o centro, a página identifica a área aproximada de 10 km.
- **Próximas passagens** usa rumo e velocidade recebidos para projetar até 25 minutos. O destino por indicativo é uma rota habitual e pode variar naquele dia.
- **Já passaram hoje** usa a data local da cidade e as posições coletadas a partir do início do monitoramento. O período **Últimas 48 horas** da busca por endereço usa esses registros para encontrar a última passagem a até 500 m. Trechos entre posições só são interpolados quando os pontos estão próximos no tempo e a distância entre eles é plausível.
- **Histórico por endereço** consulta posições recebidas a até 500 m no arquivo público. Mostra até 120 passagens, das mais recentes para as mais antigas. Posições da mesma aeronave separadas por até cinco minutos são agrupadas. O arquivo pode ter atraso e lacunas de cobertura. A consulta envia ao serviço histórico as coordenadas e o intervalo de datas.
- **Bairro e rua** vêm do ponto mais próximo identificado no mapa. Aeronaves em baixa altitude, helicópteros e tráfego sem posição pública podem escapar da coleta.

## Créditos

- Posições de [ADS-B.lol](https://www.adsb.lol/) sob [ODbL 1.0](https://opendatacommons.org/licenses/odbl/1-0/) ou, se configurado, de [FlyItalyADSB](https://flyitalyadsb.com/) sob [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/).
- Rotas habituais e tipos de aeronave de [Virtual Radar Server Standing Data](https://github.com/vradarserver/standing-data), sob CC0, com [créditos aos colaboradores](https://www.virtualradarserver.co.uk/Credits.aspx). Os modelos embarcados em `Data/aircraft-models.json` foram extraídos do catálogo de tipos de 22/12/2026.
- Limites e endereços de [© colaboradores do OpenStreetMap](https://www.openstreetmap.org/copyright) via [Nominatim](https://operations.osmfoundation.org/policies/nominatim/).
- O histórico por endereço usa somente o [arquivo público do ADS-B.lol](https://www.adsb.lol/docs/open-data/historical), sob ODbL 1.0, indexado pelo [adsb.exposed](https://github.com/ClickHouse/adsb.exposed).
- `/dados/voos` fornece os registros locais das últimas 48 horas, com a fonte em cada aeronave.
