# OpenWigiDash-SmartLife-Tuya-Plugin

Plugin oficial do [OpenWigiDashManager](https://github.com/OpenWigiDash/OpenWigiDashManager) para controlar os
dispositivos do **Smart Life** (e do Tuya Smart) no WigiDash, pela Tuya Cloud API: a mesma nuvem do app.

## Widgets

| Widget | Tamanhos | O que faz |
|---|---|---|
| **Luz** | Mini, Small, Wide, Large | Toque liga e desliga. Arrastar para cima ou para baixo muda o brilho (no Wide e no Large tem `+` e `−`). Nas luzes coloridas, arrastar para os lados ou segurar troca a cor (branco, vermelho, laranja, amarelo, verde, ciano, azul, roxo, rosa). O tile fica na cor da luz. |
| **Tomada ou interruptor** | Mini, Small, Wide | Toque liga e desliga. Em filtro de linha ou tomada com USB, escolha a saída. |
| **Temperatura e umidade** | Small, Wide | Temperatura, umidade e bateria do sensor. Tocar relê na hora. |
| **Ar-condicionado (IR)** | Mini, Small, Wide, Large | Pelo hub de infravermelho: toque liga e desliga, arrastar para cima ou para baixo muda a temperatura (`+` e `−` no Wide e no Large), para os lados troca o modo e segurar troca a ventilação. Infravermelho não tem volta: o tile mostra o último comando mandado. |
| **Fechadura** | Mini, Small, Wide | Estado (trancada ou porta aberta, quando a fechadura informa), bateria e a última abertura, com o jeito (digital, senha, cartão, app...). Para abrir: segure até a barra encher, o tile pergunta "Abrir?" e um toque em até 6 segundos abre. Toque simples só relê. |
| **Comando** | Mini, Small, Wide | Botão livre: escolha o dispositivo, o comando (data point) e o valor. Sem valor, um comando de liga/desliga alterna. Nos controles de infravermelho (TV, ventilador, ar, DIY), escolha a tecla: as do controle ou as aprendidas no app. |

A fechadura só aparece no widget dela (no Comando, um toque abriria a porta sem confirmação).

Todos os widgets usam uma conexão só. Enquanto algum está acordado na tela, o plugin relê a lista de dispositivos
(com o estado de todos, numa chamada) a cada 15 segundos, e logo depois de cada comando. O tile já mostra o
resultado do toque antes da confirmação da nuvem; se a Tuya recusar, ele volta e mostra o motivo.

## Configurar

O plugin usa um projeto seu na [Tuya IoT Platform](https://platform.tuya.com) (grátis):

1. Crie uma conta na Tuya IoT Platform (é separada da conta do app).
2. Em **Cloud > Development > Create Cloud Project**: Industry Smart Home, Development Method **Smart Home**,
   data center **Western America** (o que atende contas do Brasil).
3. No assistente, autorize **IoT Core**, **Authorization Token Management** e **Smart Home Basic Service**. Para o ar
   por infravermelho, ative também o teste grátis do **IR Control Hub Open Service** e autorize no projeto. Para
   abrir a fechadura, faça o mesmo com o **Smart Lock Open Service** e ligue **Desbloqueio remoto** nas
   configurações da fechadura no app Smart Life.
4. Em **Devices > Link App Account > Add App Account**, leia o QR code no app Smart Life (**Eu**, ícone de QR no
   alto), com a conta dona da casa.
5. No manager, abra **Loja de plugins > Smart Life > Configurar**, cole o **Access ID** e o **Access Secret** (aba
   Overview do projeto) e clique em **Testar e salvar**. O data center é descoberto sozinho.

O Secret fica em `%LOCALAPPDATA%\OpenWigiDash\WidgetData\SmartLife\account.json`, cifrado por DPAPI para o seu
usuário do Windows.

### Erros comuns

| Código | O que fazer |
|---|---|
| 1004 | Access ID ou Access Secret errado: copie de novo da aba Overview. |
| 1106 / 28841105 | Falta vincular a conta do app (passo 4) ou autorizar a API (passo 3). |
| 28841002 | O teste grátis do IoT Core venceu: Cloud > Cloud Services > IoT Core > Extend Trial Period. |

## Desenvolver

```powershell
dotnet test tests/SmartLifePlugin.Tests
.\deploy.ps1 -RestartManager   # compila e instala no manager deste PC
```

Os testes rodam contra uma Tuya simulada (`tests/SmartLifePlugin.Tests/FakeTuya.cs`). No Windows, eles também
desenham cada tile e salvam as prévias em `previews` (o CI publica como artefato).

Para compilar contra o SDK do repositório do manager clonado ao lado: `-p:UseLocalOpenWigiSdk=true`.

## Publicar

Actions > **Release Widget (OpenWigiDash)** > Run workflow na `main`, com a versão sem o "v" (ex.:
`1.0.0-preview.1`). Publica o pacote `OpenWigiDash.SmartLife` no nuget.org por Trusted Publishing e cria a release
com o zip. Antes da primeira vez, crie a política de Trusted Publishing no nuget.org para este repositório e o
arquivo `release.yml`.

Smart Life e Tuya são marcas da Tuya Inc. Este plugin não é afiliado à Tuya.
