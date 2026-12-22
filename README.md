# City Fly

Aplicativo em Blazor Server e ASP.NET Core 10 para consultar passagens de aviões, helicópteros e outras aeronaves com posição disponível. A página tem busca por cidade ou endereço e interface em português e inglês.

## Executar

```powershell
dotnet run --project CityFly.csproj --launch-profile http
```

Abra http://localhost:5095. São Roque, SP, começa a ser monitorada na inicialização. Para consultar outro local, escolha o país, informe o estado se desejar, digite a cidade ou o endereço e pressione Enter. Quando a busca encontra mais de um resultado, a página exibe uma lista de locais para seleção.

## Hospedar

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
| `Tracking__DailyRequests` | Orçamento de consultas por dia. O padrão é 450 sem chave, 900 com chave ADS-B.lol e 8.400 com FlyItalyADSB. Ajuste conforme o plano contratado. |

A cota é dividida entre regiões ativas. Com o acesso anônimo e uma região ativa, o intervalo entre coletas é de cerca de três minutos. São Roque fica ativa continuamente. Outras cidades ficam ativas enquanto consultadas e por uma hora após a última consulta. As buscas de local são feitas sob demanda, sem autocompletar, e as respostas ficam em cache. O endereço digitado vai para o geocodificador para localizar o ponto e fica fora do SQLite.

## Como interpretar a lista

- **Sobre a cidade** indica uma posição recente dentro do município. Quando a base geográfica fornece apenas o centro, a página identifica a área aproximada de 10 km.
- **Próximas passagens** usa rumo e velocidade recebidos para projetar até 25 minutos. O destino por indicativo é uma rota habitual e pode variar naquele dia.
- **Já passaram hoje** usa a data local da cidade e as posições coletadas a partir do início do monitoramento. A consulta por endereço busca o último registro a até 500 m, dentro das últimas 48 horas. Trechos entre posições só são interpolados quando os pontos estão próximos no tempo e a distância entre eles é plausível.
- **Bairro e rua** vêm do ponto mais próximo identificado no mapa. Aeronaves em baixa altitude, helicópteros e tráfego sem posição pública podem escapar da coleta.

## Créditos

- Posições de [ADS-B.lol](https://www.adsb.lol/) sob [ODbL 1.0](https://opendatacommons.org/licenses/odbl/1-0/) ou, se configurado, de [FlyItalyADSB](https://flyitalyadsb.com/) sob [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/).
- Rotas habituais e tipos de aeronave de [Virtual Radar Server Standing Data](https://github.com/vradarserver/standing-data), sob CC0, com [créditos aos colaboradores](https://www.virtualradarserver.co.uk/Credits.aspx). Os modelos embarcados em `Data/aircraft-models.json` foram extraídos do catálogo de tipos de 22/12/2026.
- Limites e endereços de [© colaboradores do OpenStreetMap](https://www.openstreetmap.org/copyright) via [Nominatim](https://operations.osmfoundation.org/policies/nominatim/).
- `/dados/voos` fornece os registros locais das últimas 48 horas, com a fonte em cada aeronave. Para dados anteriores ao início do City Fly, o [arquivo histórico diário do ADS-B.lol](https://www.adsb.lol/docs/open-data/historical) está disponível separadamente.
